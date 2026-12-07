#!/usr/bin/env bash
set -euo pipefail

# ──────────────────────────────────────────────────────────────────────────────
# OpenMono.ai — Strata inference backend manager (Linux only)
#
# Strata (https://github.com/Niko1221/Strata, MIT License) runs the
# Qwen3.8-Flash-Next model on a regular gaming PC (NVIDIA/AMD GPU, 12GB+ VRAM)
# and serves an OpenAI-compatible API at http://127.0.0.1:7474/v1
# (plus /v1/messages for Anthropic-style clients and /v1/responses).
#
# OpenMono does NOT vendor Strata. This script clones upstream Strata next to
# the install (default ~/strata), drives its documented Linux flow
# (./setup.sh --check / --yes ...), and manages the server process it writes
# (run-<model>.sh). The .NET agent then talks to Strata exactly like any other
# OpenAI-compatible provider — any API key and any model name work.
#
# State: ~/.openmono/strata.env  (STRATA_DIR, INFERENCE_PORT, STRATA_MODEL, ...)
#
# Usage:
#   strata.sh check            # hardware preflight (no changes besides Strata's own python venv probe)
#   strata.sh install [--yes] [--family qwen --model IQ2_XS ...]  # clone + auto-install CUDA 13.x if needed + ./setup.sh --no-start
#   strata.sh start            # launch run-<model>.sh detached, wait for /health
#   strata.sh bridge-start|bridge-stop   # the docker-bridge relay that lets the agent container reach Strata
#   strata.sh stop             # stop the server process
#   strata.sh status           # /health + /v1/models summary (for `openmono status`)
#   strata.sh logs [--tail N]  # tail the server log
#   strata.sh update           # git pull + ./update.sh (no start)
#   strata.sh update-cuda      # install/refresh the CUDA 13.x toolkit (sudo)
#
# Env overrides:
#   STRATA_DIR     where Strata lives            (default ~/strata)
#   INFERENCE_PORT server port                   (default 7474)
#   STRATA_PORT    legacy alias for INFERENCE_PORT (read-only migration)
#   STRATA_FAMILY  qwen|swift|coder|unsloth      (default qwen)
#   STRATA_MODEL   Q2_0|IQ2_XS|IQ3_XXS|IQ3_S|... (default: setup picks for the RAM)
#   STRATA_CONTEXT context tokens                (default: setup picks for the VRAM)
#   STRATA_VISION  yes|no|cpu                    (default yes; asked with --options)
#   INFERENCE_PARALLEL parallel slots (batch)     (default: setup picks, 1)
#   STRATA_PARALLEL legacy alias for INFERENCE_PARALLEL (read-only migration)
#   STRATA_DATA_DIR model-file dir               (default <STRATA_DIR>-data next to Strata)
#   STRATA_HOST    address Strata binds          (default 127.0.0.1; a non-loopback address needs a key)
#   STRATA_BRIDGE_HOST docker-bridge address the container relay listens on
#                  (default: auto-detected docker bridge gateway; off = no relay)
#   STRATA_API_KEY key Strata requires           (default: docker/.llama-api-key, else LLAMA_API_KEY in docker/.env)
# ──────────────────────────────────────────────────────────────────────────────

STRATA_REPO="https://github.com/Niko1221/Strata.git"

# Capture values the caller exported BEFORE we apply defaults, so load_env()
# can let explicit env win over the persisted strata.env. apply_settings.sh
# writes strata.env as *applied* state; an explicit INFERENCE_PORT=... on the
# command line must still override it. STRATA_PORT is accepted only from legacy
# callers/installs.
_STRATA_DIR_ENV="${STRATA_DIR:-}"
_INFERENCE_PORT_ENV="${INFERENCE_PORT:-}"
_STRATA_PORT_ENV="${STRATA_PORT:-}"
_INFERENCE_PARALLEL_ENV="${INFERENCE_PARALLEL:-}"
_STRATA_PARALLEL_ENV="${STRATA_PARALLEL:-}"
_STRATA_FAMILY_ENV="${STRATA_FAMILY:-}"
_STRATA_MODEL_ENV="${STRATA_MODEL:-}"
_STRATA_CONTEXT_ENV="${STRATA_CONTEXT:-}"
_STRATA_VISION_ENV="${STRATA_VISION:-}"
_STRATA_DATA_DIR_ENV="${STRATA_DATA_DIR:-}"
_STRATA_FLAVOR_ENV="${STRATA_FLAVOR:-}"

STRATA_DIR="${STRATA_DIR:-$HOME/strata}"
INFERENCE_PORT="${INFERENCE_PORT:-${STRATA_PORT:-7474}}"
INFERENCE_PARALLEL="${INFERENCE_PARALLEL:-${STRATA_PARALLEL:-}}"
STRATA_FAMILY="${STRATA_FAMILY:-qwen}"
STRATA_MODEL="${STRATA_MODEL:-}"
STRATA_CONTEXT="${STRATA_CONTEXT:-}"
# STRATA_VISION empty = not chosen yet: cmd_install asks interactively (with
# --options) or applies the hardware default (yes). Preset it to skip the prompt.
STRATA_VISION="${STRATA_VISION:-}"
STRATA_DATA_DIR="${STRATA_DATA_DIR:-}"
OPENMONO_STATE_DIR="${OPENMONO_STATE_DIR:-$HOME/.openmono}"
STRATA_ENV_FILE="$OPENMONO_STATE_DIR/strata.env"
STRATA_PID_FILE="$OPENMONO_STATE_DIR/strata.pid"
STRATA_LOG="$OPENMONO_STATE_DIR/strata-server.log"

# Bind address + shared API key. Strata listens on loopback only. On Linux the
# agent CONTAINER reaches the host as host.docker.internal, which is the docker
# bridge gateway address, not loopback — so a small relay (scripts/lib/tcp-forward.py)
# listens on that bridge address and forwards to Strata. The bridge address is
# not the LAN: nothing outside this machine can reach the model. Serving other
# machines is an explicit opt-in (STRATA_HOST=<address>) and requires a key.
STRATA_HOST="${STRATA_HOST:-127.0.0.1}"
STRATA_BRIDGE_HOST="${STRATA_BRIDGE_HOST:-}"
STRATA_API_KEY="${STRATA_API_KEY:-}"    # empty: key file, then docker/.env, else no auth
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
DOCKER_ENV_FILE="$REPO_DIR/docker/.env"
STRATA_KEY_FILE="${OPENMONO_INFERENCE_KEY_FILE:-$REPO_DIR/docker/.llama-api-key}"
STRATA_BRIDGE_PID_FILE="${OPENMONO_STATE_DIR:-$HOME/.openmono}/strata-bridge.pid"
STRATA_BRIDGE_LOG="${OPENMONO_STATE_DIR:-$HOME/.openmono}/strata-bridge.log"
# shellcheck source=/dev/null
source "$SCRIPT_DIR/lib/curl-key.sh"

# Strata's engine is built with CUDA 13.0 and refuses to compile against
# anything older (setup.py: need_cuda = (13, 0)).
CUDA_MIN="13.0"
# NVIDIA publishes one CUDA apt repo per Ubuntu codename; newer releases
# (e.g. 26.04 "resolute") appear there only after NVIDIA ships packages for
# them, so we fall back to the newest codename that has one, newest first.
# NOTE: these are the codenames as NVIDIA names their repo dirs (release
# numbers, not lsb-release codenames) — the dir for 24.04 "noble" is
# "ubuntu2404", NOT "ubuntunoble" (that path 404s).
CUDA_REPO_FALLBACKS=(2404 2204 2004)
CUDA_KEYRING_DEB="cuda-keyring_1.1-1_all.deb"

RED=$'\033[0;31m'; GREEN=$'\033[0;32m'; YELLOW=$'\033[1;33m'
BLUE=$'\033[38;2;163;255;102m'; NC=$'\033[0m'
info() { echo -e "${BLUE}[strata]${NC} $*"; }
ok()   { echo -e "${GREEN}[strata]${NC} $*"; }
warn() { echo -e "${YELLOW}[strata]${NC} $*" >&2; }
err()  { echo -e "${RED}[strata]${NC} $*" >&2; }

if [[ "$(uname -s)" != "Linux" ]]; then
    err "Strata backend is Linux-only in OpenMono (macOS keeps its native inference path)."
    exit 1
fi

save_env() {
    mkdir -p "$OPENMONO_STATE_DIR"
    cat > "$STRATA_ENV_FILE" <<EOF
STRATA_DIR="$STRATA_DIR"
INFERENCE_PORT="${INFERENCE_PORT:-7474}"
# Persist a resolved number, never an empty string: apply_settings.sh compares
# this against settings.json and would report drift on an empty value.
INFERENCE_PARALLEL="${INFERENCE_PARALLEL:-1}"
STRATA_FAMILY="$STRATA_FAMILY"
STRATA_MODEL="$STRATA_MODEL"
STRATA_CONTEXT="$STRATA_CONTEXT"
STRATA_VISION="$STRATA_VISION"
STRATA_DATA_DIR="$STRATA_DATA_DIR"
EOF
}

load_env() {
    # Clear the in-memory shared knobs so the persisted file (new or legacy
    # keys) can supply them; explicit caller env is restored below and wins.
    unset INFERENCE_PORT STRATA_PORT INFERENCE_PARALLEL STRATA_PARALLEL
    # shellcheck source=/dev/null
    [[ -f "$STRATA_ENV_FILE" ]] && source "$STRATA_ENV_FILE"
    # Explicit env from the caller (install.sh, openmono) overrides persisted state.
    [[ -n "$_STRATA_DIR_ENV" ]]      && STRATA_DIR="$_STRATA_DIR_ENV"
    if [[ -n "$_INFERENCE_PORT_ENV" ]]; then
        INFERENCE_PORT="$_INFERENCE_PORT_ENV"
    elif [[ -n "$_STRATA_PORT_ENV" ]]; then
        INFERENCE_PORT="$_STRATA_PORT_ENV"
    fi
    if [[ -n "$_INFERENCE_PARALLEL_ENV" ]]; then
        INFERENCE_PARALLEL="$_INFERENCE_PARALLEL_ENV"
    elif [[ -n "$_STRATA_PARALLEL_ENV" ]]; then
        INFERENCE_PARALLEL="$_STRATA_PARALLEL_ENV"
    fi
    [[ -n "$_STRATA_FAMILY_ENV" ]]   && STRATA_FAMILY="$_STRATA_FAMILY_ENV"
    [[ -n "$_STRATA_MODEL_ENV" ]]    && STRATA_MODEL="$_STRATA_MODEL_ENV"
    [[ -n "$_STRATA_CONTEXT_ENV" ]]  && STRATA_CONTEXT="$_STRATA_CONTEXT_ENV"
    [[ -n "$_STRATA_VISION_ENV" ]]   && STRATA_VISION="$_STRATA_VISION_ENV"
    [[ -n "$_STRATA_DATA_DIR_ENV" ]] && STRATA_DATA_DIR="$_STRATA_DATA_DIR_ENV"
    [[ -n "${_STRATA_FLAVOR_ENV:-}" ]] && STRATA_FLAVOR="$_STRATA_FLAVOR_ENV"
    STRATA_DIR="${STRATA_DIR:-$HOME/strata}"
    INFERENCE_PORT="${INFERENCE_PORT:-${STRATA_PORT:-7474}}"
    INFERENCE_PARALLEL="${INFERENCE_PARALLEL:-${STRATA_PARALLEL:-}}"
}

strata_is_loopback() {
    case "${1:-}" in 127.*|localhost|::1) return 0 ;; *) return 1 ;; esac
}

strata_is_wildcard() {
    case "${1:-}" in 0.0.0.0|::|"*") return 0 ;; *) return 1 ;; esac
}

# Address host-side probes use: the bind address, or loopback for a wildcard bind.
strata_probe_host() {
    if [[ -z "$STRATA_HOST" ]] || strata_is_wildcard "$STRATA_HOST"; then
        echo 127.0.0.1
    else
        echo "$STRATA_HOST"
    fi
}

strata_base_url() { echo "http://$(strata_probe_host):${INFERENCE_PORT}"; }

# The API key Strata should require: STRATA_API_KEY, else the shared server key
# file (docker/.llama-api-key, 0600), else the LLAMA_API_KEY in docker/.env — the
# same value the agent sends as a bearer token. Empty means Strata accepts any key.
strata_api_key() {
    local key=""
    if [[ -n "$STRATA_API_KEY" ]]; then printf '%s' "$STRATA_API_KEY"; return 0; fi
    if [[ -r "$STRATA_KEY_FILE" ]]; then
        IFS= read -r key < "$STRATA_KEY_FILE" || true
        key="${key%$'\r'}"
    fi
    if [[ -z "$key" && -f "$DOCKER_ENV_FILE" ]]; then
        key="$(sed -n 's/^LLAMA_API_KEY=//p' "$DOCKER_ENV_FILE" | head -1 || true)"
    fi
    printf '%s' "$key"
}

# A bind that other machines can reach must be keyed: refuse to start otherwise.
strata_check_bind() {
    if ! strata_is_loopback "$STRATA_HOST" && [[ -z "$(strata_api_key)" ]]; then
        err "STRATA_HOST=$STRATA_HOST is reachable from other machines but no API key is set."
        err "Create the shared key first (openmono setup), or use the default loopback bind."
        return 1
    fi
}

# Address the container relay listens on: STRATA_BRIDGE_HOST, else the docker
# bridge gateway. Prints nothing when no relay is wanted (explicit off, a
# wildcard bind that already covers the bridge) or no bridge exists (no Docker).
strata_bridge_ip() {
    local ip=""
    case "${STRATA_BRIDGE_HOST:-}" in off|none|false|0) return 0 ;; esac
    strata_is_wildcard "$STRATA_HOST" && return 0
    if [[ -n "${STRATA_BRIDGE_HOST:-}" ]]; then
        ip="$STRATA_BRIDGE_HOST"
    else
        if command -v docker >/dev/null 2>&1; then
            ip="$(docker network inspect bridge --format '{{(index .IPAM.Config 0).Gateway}}' 2>/dev/null || true)"
        fi
        if [[ ! "$ip" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]] && command -v ip >/dev/null 2>&1; then
            ip="$(ip -4 -o addr show dev docker0 2>/dev/null | awk '{split($4, a, "/"); print a[1]; exit}' || true)"
        fi
    fi
    [[ "$ip" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]] && printf '%s' "$ip"
    return 0
}

bridge_forward_running() {
    local pid
    [[ -f "$STRATA_BRIDGE_PID_FILE" ]] || return 1
    pid="$(cat "$STRATA_BRIDGE_PID_FILE" 2>/dev/null || true)"
    [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null && ps -p "$pid" -o args= 2>/dev/null | grep -q 'tcp-forward\.py'
}

bridge_forward_stop() {
    local pid
    if bridge_forward_running; then
        pid="$(cat "$STRATA_BRIDGE_PID_FILE")"
        kill "$pid" 2>/dev/null || true
    fi
    rm -f "$STRATA_BRIDGE_PID_FILE"
}

# Start (or keep) the container relay: <bridge address>:<port> -> Strata. Safe to
# call before Strata is up (connections just fail until it is). Never fatal.
bridge_forward_start() {
    local ip
    ip="$(strata_bridge_ip)"
    if [[ -z "$ip" ]]; then
        bridge_forward_stop
        return 0
    fi
    if ! command -v python3 >/dev/null 2>&1; then
        warn "python3 not found — cannot start the container relay; the agent container will not reach Strata."
        return 0
    fi
    if bridge_forward_running && ps -p "$(cat "$STRATA_BRIDGE_PID_FILE")" -o args= | grep -qF -- "$ip $INFERENCE_PORT "; then
        return 0
    fi
    bridge_forward_stop
    mkdir -p "$OPENMONO_STATE_DIR"
    nohup python3 "$SCRIPT_DIR/lib/tcp-forward.py" "$ip" "$INFERENCE_PORT" "$(strata_probe_host)" "$INFERENCE_PORT" \
        >> "$STRATA_BRIDGE_LOG" 2>&1 &
    echo "$!" > "$STRATA_BRIDGE_PID_FILE"
    sleep "${STRATA_BRIDGE_SETTLE:-0.3}"
    if ! bridge_forward_running; then
        rm -f "$STRATA_BRIDGE_PID_FILE"
        warn "Could not listen on $ip:$INFERENCE_PORT for the agent container (see $STRATA_BRIDGE_LOG)."
        warn "If a Strata started before this update still holds the port, restart it: strata.sh restart"
        return 0
    fi
    info "Container relay: $ip:$INFERENCE_PORT -> $(strata_probe_host):$INFERENCE_PORT (docker bridge only, not the LAN)"
}

# curl against Strata, adding the shared key when one is set. Strata gates
# /v1/models, /props, /slots and /status behind it (NOT /health).
strata_curl() {
    om_bearer_curl "$(strata_api_key)" "$@"
}

# Point the model's run config at the loopback bind + the shared API key. Runs on
# every start, so it also repairs installs made before this (a 0.0.0.0 host, a
# group-readable config) and manual edits. Idempotent.
ensure_server_config() {
    local run_script="$1" cfg_path key
    # Strata's run script quotes EVERY token, the flag included — the line reads
    #   ... "--engine" "strata" "--config" "/path/strata-x.json" "--port" "7474"
    # so the path sits between the flag's closing quote and the path's quote.
    # (Matching `--config[[:space:]]*"` there captured a lone space and silently
    # did nothing.)
    cfg_path="$(sed -n 's/.*--config["[:space:]]*"\([^"]*\)".*/\1/p' "$run_script" 2>/dev/null | head -1)"
    if [[ -z "$cfg_path" || ! -f "$cfg_path" ]]; then
        # Fall back to the most recently written model config beside Strata.
        cfg_path="$(ls -t "$STRATA_DIR"/strata-*.json 2>/dev/null | head -1 || true)"
    fi
    if [[ -z "$cfg_path" || ! -f "$cfg_path" ]]; then
        warn "Could not find Strata's model config to set host/api-key — the agent container may not reach it."
        warn "Set it by hand: add  \"host\": \"$STRATA_HOST\"  to the strata-*.json beside Strata, then restart."
        return 0
    fi
    if ! command -v python3 >/dev/null 2>&1; then
        warn "python3 not found — skipping the Strata run-config update (host/api-key)."
        return 0
    fi
    # The key reaches the helper through its environment, not argv; the helper
    # replaces the file atomically and leaves it 0600 (it holds the key).
    OM_STRATA_KEY="$(strata_api_key)" python3 "$SCRIPT_DIR/lib/strata-config.py" "$cfg_path" \
        --host "$STRATA_HOST" --parallel "$INFERENCE_PARALLEL" --label strata || true
}

ensure_clone() {
    if [[ -f "$STRATA_DIR/setup.sh" ]]; then
        return 0
    fi
    if [[ -e "$STRATA_DIR" && ! -d "$STRATA_DIR" ]]; then
        err "$STRATA_DIR exists and is not a directory."
        exit 1
    fi
    info "Cloning Strata ($STRATA_REPO) into $STRATA_DIR ..."
    info "Upstream project is MIT-licensed; see $STRATA_DIR/LICENSE after clone."
    git clone "$STRATA_REPO" "$STRATA_DIR" \
        || { err "git clone failed — check network access to github.com"; exit 1; }
    ok "Strata cloned."
}

# Resolve the run script Strata's setup wrote (run-<family-tag>_<size>.sh, lower case).
find_run_script() {
    local s
    s="$(ls -t "$STRATA_DIR"/run-*.sh 2>/dev/null | head -1 || true)"
    echo "$s"
}

# ── CUDA toolkit detection ─────────────────────────────────────────────────────
# Strata's ready-made Linux engine is built with CUDA 13.0; when it must compile
# the engine itself it hard-requires nvcc >= 13.0 (setup.py: need_cuda = (13, 0)).
# Strata's own find_nvcc() looks, in order: $STRATA_NVCC, `nvcc` on PATH,
# $CUDA_HOME/bin/nvcc, $CUDA_PATH/bin/nvcc, /usr/local/cuda*/bin/nvcc,
# /opt/cuda*/bin/nvcc — and rejects anything older than 13.0.
#
# We mirror that search here so `check` / `update` can tell the user exactly what
# is missing before Strata's 40- minute auto-installer (which only knows
# Ubuntu 22.04/24.04 and Debian 12/13) gives up on any other distro.
cuda_toolkit_root() {
    local cand
    if [[ -n "${STRATA_NVCC:-}" && -x "$STRATA_NVCC" ]]; then
        echo "$STRATA_NVCC"; return
    fi
    # If a nvcc on PATH is already 13.x, it wins (matches Strata's own order).
    if command -v nvcc >/dev/null 2>&1; then
        local pv
        pv="$(nvcc --version 2>/dev/null | sed -n 's/.*release \([0-9][0-9]*\.[0-9][0-9]*\).*/\1/p' | head -1)"
        if [[ "$pv" =~ ^13\. ]]; then
            command -v nvcc; return
        fi
        # Stale distro toolkit (e.g. Ubuntu's 12.x nvidia-cuda-toolkit) on PATH:
        # keep looking for a proper 13.x install below, and only fall back to
        # the PATH one if nothing better is found.
        _stale_nvcc="$(command -v nvcc)"
    fi
    # NOTE: this script is bash-only (#!/usr/bin/env bash). In bash, an
    # unmatched glob stays a literal string, so the -x test below is false
    # and the loop simply moves on — no special handling needed.
    for cand in \
        "${CUDA_HOME:-/usr/local/cuda}/bin/nvcc" \
        "${CUDA_PATH:-/usr/local/cuda}/bin/nvcc" \
        /usr/local/cuda*/bin/nvcc \
        /opt/cuda*/bin/nvcc; do
        [[ -x "$cand" ]] && { echo "$cand"; return; }
    done
    if [[ -n "${_stale_nvcc:-}" ]]; then
        echo "$_stale_nvcc"; return
    fi
    return 1
}

cuda_toolkit_version() {
    local nvcc
    nvcc="$(cuda_toolkit_root || true)"
    [[ -z "$nvcc" ]] && { echo ""; return; }
    "$nvcc" --version 2>/dev/null | sed -n 's/.*release \([0-9][0-9]*\.[0-9][0-9]*\).*/\1/p' | head -1
}

cuda_driver_version() {
    nvidia-smi --query-gpu=driver_version --format=csv,noheader 2>/dev/null | head -1
}

# Print a one-screen summary of the CUDA toolchain state. Used by `check` and
# `update` so a failing install says what is wrong instead of "install from
# nvidia.com".
print_cuda_status() {
    local distro_id distro_ver nvcc_path cuda_v drv
    distro_id="$(sed -n 's/^ID=//p' /etc/os-release 2>/dev/null | tr -d '"' | head -1)"
    distro_ver="$(sed -n 's/^VERSION_ID=//p' /etc/os-release 2>/dev/null | tr -d '"' | head -1)"
    nvcc_path="$(cuda_toolkit_root || true)"
    cuda_v="$(cuda_toolkit_version)"
    drv="$(cuda_driver_version)"
    echo "  distro:        ${distro_id:-?} ${distro_ver:-?}"
    echo "  nvcc path:     ${nvcc_path:-<not found>}"
    echo "  CUDA toolkit:  ${cuda_v:-<none>}"
    echo "  GPU driver:    ${drv:-<nvidia-smi not available>}"
    if [[ -z "$cuda_v" ]]; then
        warn "No CUDA toolkit found. Strata needs CUDA >= ${CUDA_MIN} to compile its engine on Linux."
        warn "Run 'bash scripts/strata.sh update-cuda' to install it automatically (sudo required)."
    elif [[ ! "$cuda_v" =~ ^13\. ]]; then
        warn "CUDA $cuda_v is older than Strata's minimum (${CUDA_MIN})."
        warn "Run 'bash scripts/strata.sh update-cuda' to install CUDA 13.x automatically (sudo required)."
    else
        ok "CUDA $cuda_v is OK for Strata."
    fi
    if [[ -n "$drv" ]]; then
        local drv_major="${drv%%.*}"
        if [[ "$drv_major" =~ ^[0-9]+$ ]] && (( drv_major < 580 )); then
            warn "GPU driver $drv is older than Strata's minimum (580 for CUDA 13). Update the driver and reboot."
        fi
    fi
}

cmd_check() {
    ensure_clone
    info "CUDA toolchain:"
    print_cuda_status
    echo ""
    info "Running Strata hardware preflight (./setup.sh --check) ..."
    (cd "$STRATA_DIR" && ./setup.sh --check)
}

# List the exact cuda-toolkit-13-N package names visible to apt right now
# (the caller has already added the repo and run apt-get update). Enumerated
# from `apt-cache` itself — nothing is hardcoded — so whatever NVIDIA ships
# in the active repos (13-0, 13-3, 13-4, 13-5, ...) is discovered live.
_cuda_available_pkgs() {
    # `apt-cache pkgnames <prefix>` lists EVERY package name APT knows that
    # starts with the prefix — so this yields cuda-toolkit-13, -13-0, -13-3,
    # -13-4, ... . (`apt-cache show cuda-toolkit-13` would only ever print
    # the one "cuda-toolkit-13" meta-package, not its versioned siblings.)
    apt-cache pkgnames cuda-toolkit-13 2>/dev/null \
        | grep -E '^cuda-toolkit-13(-[0-9]+)?$' \
        | sort -uV
}

# Pick the CUDA toolkit package to install:
#   - OPENMONO_CUDA_PKG, if it is actually visible to apt;
#   - else the pinned default (cuda-toolkit-13-0, what Strata's prebuilt
#     engine was built with), if apt has it;
#   - else the NEWEST 13.x minor apt can see (e.g. ubuntu2604 only carries
#     the rolling 13-3/13-4 — fine, Strata only needs nvcc >= 13.0).
# Echoes the package name; returns 1 when no CUDA 13.x package is visible.
_cuda_pick_package() {
    local pinned="${OPENMONO_CUDA_PKG:-cuda-toolkit-13-0}"
    local avail p
    avail="$(_cuda_available_pkgs)"
    [[ -n "$avail" ]] || return 1
    local want="${OPENMONO_CUDA_PKG:-}"
    if [[ -n "$want" ]] && printf '%s\n' "$avail" | grep -qxF "$want"; then
        echo "$want"
        return 0
    fi
    if [[ "$pinned" != "cuda-toolkit-13-0" ]] && printf '%s\n' "$avail" | grep -qxF "$pinned"; then
        echo "$pinned"
        return 0
    fi
    if printf '%s\n' "$avail" | grep -qxF "cuda-toolkit-13-0"; then
        echo "cuda-toolkit-13-0"
        return 0
    fi
    p="$(printf '%s\n' "$avail" | grep -vxF 'cuda-toolkit-13' | sort -V | tail -1)"
    [[ -n "$p" ]] || return 1
    echo "$p"
}

# Install the CUDA 13.x toolkit via NVIDIA's official apt repo (same keyring
# flow Strata's own installer uses), but robust against both known failure
# modes on new Ubuntu releases:
#   - no repo dir for the release yet (brand-new Ubuntu) → fall back to the
#     newest published dir;
#   - the repo exists but NVIDIA has pruned the pinned package (e.g.
#     ubuntu2604 only carries the rolling cuda-toolkit-13-3/13-4) → use the
#     newest dir that still has it, or a newer 13.x package from the native
#     repo. Strata only needs nvcc >= 13.0.
# Returns 0 when a usable 13.x nvcc exists.
install_cuda_toolkit() {
    local id ver cn arch cn_num repo_dir repo_url cur
    id="$(sed -n 's/^ID=//p' /etc/os-release 2>/dev/null | tr -d '"')"
    ver="$(sed -n 's/^VERSION_ID=//p' /etc/os-release 2>/dev/null | tr -d '"')"
    cn="$(. /etc/os-release 2>/dev/null && echo "${UBUNTU_CODENAME:-}")"
    if [[ -z "$cn" && -f /etc/upstream-release/lsb-release ]]; then
        cn="$(. /etc/upstream-release/lsb-release 2>/dev/null && echo "${DISTRIB_CODENAME:-}")"
    fi
    [[ -z "$cn" ]] && cn="$(. /etc/os-release 2>/dev/null && echo "${VERSION_CODENAME:-}")"

    if [[ "$id" != "ubuntu" ]] && ! printf '%s' "${ID_LIKE:-}" | grep -qw ubuntu; then
        err "Automatic CUDA install supports Ubuntu and Ubuntu derivatives."
        err "On this distro ($id $ver) install it yourself:"
        err "  https://developer.nvidia.com/cuda-downloads   (needs CUDA 13.x)"
        return 1
    fi
    # NVIDIA's repo dirs use their own arch names — x86_64, NOT dpkg's
    # "amd64"; sbsa, NOT "arm64". Passing dpkg's value straight through
    # 404s every URL (this is what broke on Ubuntu 26.04).
    case "$(dpkg --print-architecture 2>/dev/null || uname -m)" in
        amd64|x86_64)  arch="x86_64" ;;
        arm64|aarch64) arch="sbsa" ;;
        *)             arch="$(uname -m)" ;;
    esac
    # NVIDIA's repo dirs are named by release number (ubuntu2404), not by
    # lsb-release codename (noble) — the codename path 404s even on the
    # distros where the repo exists.
    cn_num="${ver//./}"
    [[ -n "$cn_num" ]] || cn_num="${cn//[^0-9]/}"
    [[ -n "$cn_num" ]] || { err "Cannot determine the Ubuntu release number from /etc/os-release."; return 1; }
    repo_dir="ubuntu${cn_num}"
    repo_url="https://developer.download.nvidia.com/compute/cuda/repos/${repo_dir}/${arch}"
    # Pinned by default (Strata's prebuilt engine is built with 13.0 and the
    # upstream installer installs 13-0 too); overridable, and _cuda_pick_package
    # falls back to a newer 13.x minor when the repo has pruned it.
    local pinned="${OPENMONO_CUDA_PKG:-cuda-toolkit-13-0}"
    local fallbacks=() t
    for t in "${CUDA_REPO_FALLBACKS[@]}"; do
        fallbacks+=("https://developer.download.nvidia.com/compute/cuda/repos/ubuntu${t}/${arch}")
    done

    info "Adding NVIDIA CUDA apt repo (${repo_dir} / ${arch}) ..."
    if ! curl -fsSL --max-time 30 "${repo_url}/${CUDA_KEYRING_DEB}" | sudo dpkg -i; then
        # The native dir does not exist yet (brand-new release) — fall back to
        # the newest published dir, newest first.
        for t in "${CUDA_REPO_FALLBACKS[@]}"; do
            info "Trying the ubuntu${t} repo ..."
            if curl -fsSL --max-time 30 "https://developer.download.nvidia.com/compute/cuda/repos/ubuntu${t}/${arch}/${CUDA_KEYRING_DEB}" | sudo dpkg -i; then
                warn "No CUDA repo for Ubuntu ${ver} yet — using the ubuntu${t} repo (packages are compatible)."
                repo_dir="ubuntu${t}"
                repo_url="https://developer.download.nvidia.com/compute/cuda/repos/ubuntu${t}/${arch}"
                break
            fi
        done
        [[ "$repo_dir" == "ubuntu${cn_num}" ]] || { err "Could not reach any NVIDIA CUDA apt repo."
            err "Checked: ${repo_dir} $(for t in "${CUDA_REPO_FALLBACKS[@]}"; do printf 'ubuntu%s ' "$t"; done)"; return 1; }
    fi
    if ! sudo apt-get update; then
        err "apt-get update failed after adding the CUDA repo."
        return 1
    fi

    # Which package? The pinned one if the active repo has it; otherwise the
    # newest 13.x minor the active repo carries (e.g. ubuntu2604 only ships
    # the rolling 13-3/13-4 — fine, Strata only needs nvcc >= 13.0).
    local pkg=""
    pkg="$(_cuda_pick_package)"
    if [[ -z "$pkg" ]]; then
        # The active repo exposes no CUDA 13.x package (newer distro dirs
        # prune older minors, or the dir only carries the keyring). Try the
        # other release dirs before giving up.
        for url in "${fallbacks[@]}"; do
            [[ "$url" == "$repo_url" ]] && continue
            local d
            d="$(basename "$(dirname "$(dirname "$url")")")"
            if curl -fsSL --max-time 30 "${url}/${CUDA_KEYRING_DEB}" | sudo dpkg -i && sudo apt-get update; then
                info "Also added the ${d} CUDA repo ..."
                pkg="$(_cuda_pick_package)"
                [[ -n "$pkg" ]] && { repo_dir="$d"; repo_url="$url"; break; }
            fi
        done
    fi
    if [[ -z "$pkg" ]]; then
        err "No CUDA 13.x package is installable from any reachable NVIDIA repo (${pinned} expected in ${repo_dir})."
        err "Install it manually: https://developer.nvidia.com/cuda-downloads (CUDA 13.x), then retry."
        return 1
    fi

    info "Installing ${pkg} from ${repo_dir} (about 4 GB; sudo may ask for your password) ..."
    if ! sudo apt-get install -y "$pkg"; then
        err "apt install ${pkg} failed."
        return 1
    fi

    # Prefer the NVIDIA 13.x toolkit over any stale distro nvcc (e.g. the
    # 12.x from Ubuntu's own nvidia-cuda-toolkit) by putting it first on PATH
    # for this session and for future shells.
    local c13
    # Newest 13.x (e.g. cuda-13.4 when both 13.0 and 13.4 are installed —
    # 13-4 sorts after 13.0 in plain lexicographic order).
    c13="$(ls -d /usr/local/cuda-13* 2>/dev/null | sort -V | tail -1 || true)"
    [[ -n "$c13" ]] || c13="$(readlink -f /usr/local/cuda 2>/dev/null || true)"
    if [[ -n "$c13" && -x "$c13/bin/nvcc" ]]; then
        export PATH="$c13/bin:$PATH"
        local rc
        for rc in "$HOME/.bashrc" "$HOME/.profile" "$HOME/.zshrc"; do
            if [[ -f "$rc" ]] && ! grep -q "local/cuda" "$rc" 2>/dev/null; then
                {
                    echo ""
                    echo "# CUDA toolkit (added by openmono strata.sh)"
                    echo 'export PATH="/usr/local/cuda/bin:$PATH"'
                } >> "$rc"
                info "Added /usr/local/cuda/bin to PATH in $(basename "$rc")"
            fi
        done
    fi

    cur="$(cuda_toolkit_version)"
    if [[ "$cur" =~ ^13\. ]]; then
        ok "CUDA $cur installed at $(cuda_toolkit_root) (Strata minimum: ${CUDA_MIN})."
        return 0
    else
        err "Install finished but the active nvcc reports '${cur:-unknown}', not 13.x."
        err "Run: export PATH=/usr/local/cuda/bin:\$PATH   and check: nvcc --version"
        return 1
    fi
}

# Install (or refresh) the CUDA 13.x toolkit. Safe to run from `openmono setup`
# — it is a no-op when a 13.x toolkit is already active.
cmd_update_cuda() {
    local cur
    cur="$(cuda_toolkit_version)"
    info "Current CUDA toolkit: ${cur:-<none>}"
    if [[ "$cur" =~ ^13\. ]]; then
        info "Refreshing CUDA 13.x packages (sudo may ask for your password) ..."
        sudo apt-get update
        # Refresh whichever 13.x package this box actually has installed
        # (e.g. cuda-toolkit-13-3 on ubuntu2604, where 13-0 is not published).
        local refresh_pkg
        refresh_pkg="$(dpkg-query -W -f'${Package}\n' 'cuda-toolkit-13*' 2>/dev/null | grep -v '^cuda-toolkit-13$' | head -1 || true)"
        [[ -n "$refresh_pkg" ]] || refresh_pkg="$(dpkg-query -W -f'${Package}\n' 'cuda-toolkit-13*' 2>/dev/null | head -1 || true)"
        if [[ -n "$refresh_pkg" ]]; then
            sudo apt-get install --only-upgrade -y "$refresh_pkg" || true
        else
            sudo apt-get install --only-upgrade -y cuda-toolkit-13-0 || true
        fi
        ok "CUDA toolkit refreshed to $(cuda_toolkit_version)."
        return 0
    fi
    info "Installing CUDA 13.x toolkit (Strata needs >= ${CUDA_MIN}) ..."
    install_cuda_toolkit
}

# Ask whether to enable vision (image input). Sets STRATA_VISION to
# yes|cpu|no. Without --options setup defaults it ON (the policy table in
# docs/MODELS.md: vision is on wherever a projector exists). --options makes it
# a question; an explicit STRATA_VISION= / --vision= always wins.
_prompt_vision() {
    if [[ "${STRATA_YES:-0}" == "1" || "${OPENMONO_ASSUME_YES:-0}" == "1" || ! -t 0 || "${OPENMONO_SETUP_OPTIONS:-0}" != "1" ]]; then
        STRATA_VISION="yes"
        info "Vision (image input): $STRATA_VISION (default). Change it with --options, or later: STRATA_VISION=no bash scripts/strata.sh install"
        return 0
    fi
    echo ""
    echo "  Enable vision (image input)? The projector adds ~900 MB of"
    echo "  weights and ~1-2 GB of VRAM/RAM headroom use; it lets the agent"
    echo "  read screenshots and image files (@image.png in chat)."
    echo ""
    echo "    1) yes — vision on the GPU (recommended on NVIDIA)"
    echo "    2) cpu — vision encoded on the CPU (saves VRAM, slower)"
    echo "    3) no  — text only"
    echo ""
    printf "  Vision? [default: 1 (yes)]: "
    local ans; read -r ans || ans=""
    case "${ans:-1}" in
        1|y|Y|yes|YES) STRATA_VISION="yes" ;;
        2|c|C|cpu)     STRATA_VISION="cpu" ;;
        3|n|N|no|NO)   STRATA_VISION="no" ;;
        *)             STRATA_VISION="yes" ;;
    esac
    info "Vision: $STRATA_VISION"
}

# The RTX 3060 12GB profile serves Inkling with the Strata 0.2.22 terminal
# (`strata launch`). Flash-Next installs leave STRATA_FLAVOR empty and keep
# the git-clone setup.sh path below.
use_rtx3060_cli() {
    [[ "${STRATA_FLAVOR:-}" == "cli-0.2.22" ]]
}

# Qwen4-35B-A3B is Strata v0.2.26, not the Flash-Next clone. scripts/qwen4.sh
# owns install, start, stop, status, and logs for that flavor.
use_qwen4_cli() {
    [[ "${STRATA_FLAVOR:-}" == "qwen4-0.2.26" ]]
}

cmd_install() {
    # `--yes` is consumed here (added to setup args); everything else after
    # `install` is forwarded to Strata's setup.sh verbatim,
    # e.g.: strata.sh install --yes --family coder
    # Pick up a persisted install (dir/model/port/slots) so a re-run resumes it;
    # explicitly exported STRATA_* values still win over strata.env.
    load_env
    if use_rtx3060_cli; then
        exec bash "$SCRIPT_DIR/rtx3060-12gb.sh" prepare "$@"
    fi
    if use_qwen4_cli; then
        exec bash "$SCRIPT_DIR/qwen4.sh" prepare "$@"
    fi
    ensure_clone
    # Vision (image input) is a user choice, not a silent default. Prompt unless
    # STRATA_VISION was preset (env) or --vision was passed through to setup.sh.
    local _vision_passed=0
    for arg in "$@"; do [[ "$arg" == "--vision" || "$arg" == --vision=* ]] && _vision_passed=1; done
    if [[ -z "$STRATA_VISION" && "$_vision_passed" == "0" ]]; then
        _prompt_vision
    fi
    local extra=()
    local setup_args=()
    local arg
    for arg in "$@"; do
        case "$arg" in
            --yes|-y) setup_args+=(--yes) ;;
            *) extra+=("$arg") ;;
        esac
    done
    [[ "${STRATA_YES:-0}" == "1" ]] && setup_args+=(--yes)
    [[ -n "$STRATA_FAMILY" ]] && setup_args+=(--family "$STRATA_FAMILY")
    [[ -n "$STRATA_MODEL" ]] && setup_args+=(--model "$STRATA_MODEL")
    [[ -n "$STRATA_CONTEXT" ]] && setup_args+=(--context "$STRATA_CONTEXT")
    [[ -n "$STRATA_VISION" ]] && setup_args+=(--vision "$STRATA_VISION")
    # Always pass the port explicitly: the old code skipped 8080 (the former
    # default), which left setup.py choosing on its own. 7474 is now canonical.
    [[ -n "$INFERENCE_PORT" ]] && setup_args+=(--port "$INFERENCE_PORT")
    [[ -n "$INFERENCE_PARALLEL" ]] && setup_args+=(--parallel "$INFERENCE_PARALLEL")
    [[ -n "$STRATA_DATA_DIR" ]] && setup_args+=(--data-dir "$STRATA_DATA_DIR")
    # Bind loopback. The key is NOT passed here (it would sit in this process's
    # argv); ensure_server_config writes it into the 0600 run config before the
    # first start, and setup runs with --no-start.
    setup_args+=(--host "$STRATA_HOST")
    setup_args+=(--no-start)
    info "CUDA toolchain (Strata needs >= ${CUDA_MIN} to compile the engine on Linux):"
    print_cuda_status
    # Auto-fix: if there is no usable 13.x toolkit, install one NOW instead of
    # letting Strata's build burn ~40 minutes only to fail at the end.
    # (Strata's own auto-installer only knows ubuntu2204/2404 + debian12/13;
    # on any other Ubuntu this is the only working path.)
    local cuda_v_now
    cuda_v_now="$(cuda_toolkit_version)"
    if [[ ! "$cuda_v_now" =~ ^13\. ]]; then
        echo ""
        if [[ "${STRATA_YES:-0}" == "1" || "${setup_args[*]:-}" == *--yes* || "${OPENMONO_ASSUME_YES:-0}" == "1" || ! -t 0 ]]; then
            info "CUDA ${cuda_v_now:-none} does not satisfy the ${CUDA_MIN} requirement — installing it now (sudo; ~4 GB) ..."
        else
            printf "  CUDA ${cuda_v_now:-none} does not satisfy the ${CUDA_MIN} requirement. Install CUDA 13.x now? [Y/n] "
            local _cuda_answer
            read -r _cuda_answer || _cuda_answer=""
            case "${_cuda_answer:-Y}" in
                [Nn]*) err "Aborted — run 'bash scripts/strata.sh update-cuda' later, then retry the install."; exit 1 ;;
            esac
        fi
        if ! install_cuda_toolkit; then
            err "Automatic CUDA install failed. Manual fallback: https://developer.nvidia.com/cuda-downloads (CUDA 13.x), then retry."
            exit 1
        fi
        echo ""
        info "CUDA toolchain after install:"
        print_cuda_status
        echo ""
    fi
    info "Installing Strata model (this downloads ~70 GB on first run; resumable) ..."
    info "  setup args: ${setup_args[*]} ${extra[*]}"
    info "  Strata will prompt unless --yes was passed (non-interactive installs add it)."
    # Stream Strata's output live AND capture it in its own log file. A bare
    # `./setup.sh` call would let its error output vanish into the terminal
    # (interleaved with prompts) or the OpenMono log (stderr only) — neither
    # is easy to find later. On failure we tail the capture so the real error
    # is always on screen and in the OpenMono log.
    local strata_out
    mkdir -p "$OPENMONO_STATE_DIR"
    strata_out="$OPENMONO_STATE_DIR/strata-setup.log"
    (cd "$STRATA_DIR" && ./setup.sh "${setup_args[@]}" "${extra[@]}") 2>&1 | tee -a "$strata_out"
    local setup_rc=${PIPESTATUS[0]}
    if [ "$setup_rc" -ne 0 ]; then
        echo ""
        err "Strata ./setup.sh failed (exit $setup_rc) — last 30 lines:"
        tail -n 30 "$strata_out" | sed 's/^/    /'
        echo ""
        err "Full Strata setup output: $strata_out"
        exit "$setup_rc"
    fi
    save_env
    ok "Strata installed. Start it with: openmono start   (or scripts/strata.sh start)"
    ok "Browse the model UI at: $(strata_base_url)  (after start)"
}

server_wait_healthy() {
    # STRATA_WAIT_STEPS / STRATA_WAIT_SECS override the probe count and interval
    # (tests run fast); the defaults are unchanged.
    local tries="${STRATA_WAIT_STEPS:-${1:-36}}" secs="${STRATA_WAIT_SECS:-5}" url
    url="$(strata_base_url)/health"
    for ((i = 1; i <= tries; i++)); do
        if curl -sf "$url" &>/dev/null; then
            return 0
        fi
        sleep "$secs"
        printf "."
    done
    return 1
}

cmd_start() {
    load_env
    strata_check_bind || exit 1
    if use_rtx3060_cli; then
        # rtx3060-12gb.sh serve starts the container relay itself.
        STRATA_HOST="$STRATA_HOST" exec bash "$SCRIPT_DIR/rtx3060-12gb.sh" serve "$@"
    fi
    if use_qwen4_cli; then
        exec bash "$SCRIPT_DIR/qwen4.sh" serve "$@"
    fi
    if [[ ! -f "$STRATA_DIR/setup.sh" ]]; then
        err "Strata is not installed at $STRATA_DIR. Run: openmono setup   (or scripts/strata.sh install)"
        exit 1
    fi
    if curl -sf "$(strata_base_url)/health" &>/dev/null; then
        bridge_forward_start
        ok "Strata already serving at $(strata_base_url)"
        return 0
    fi
    local run_script
    run_script="$(find_run_script)"
    if [[ -z "$run_script" ]]; then
        err "No run-*.sh found in $STRATA_DIR — install first: scripts/strata.sh install"
        exit 1
    fi
    # Make sure the run config binds a container-reachable address and carries
    # the shared API key (repairs installs made before setup got --host/--api-key).
    ensure_server_config "$run_script"
    bridge_forward_start
    info "Starting Strata ($run_script) detached ..."
    mkdir -p "$OPENMONO_STATE_DIR"
    # Strata's run script is foreground-oriented; detach so the shell returns.
    nohup bash "$run_script" > "$STRATA_LOG" 2>&1 &
    echo "$!" > "$STRATA_PID_FILE"
    info "Waiting for $(strata_base_url)/health (first boot loads 35-55 GB; PC may feel slow for 1-3 min) ..."
    if server_wait_healthy 36; then
        echo ""
        ok "Strata is healthy at $(strata_base_url)  (OpenAI base: $(strata_base_url)/v1)"
    else
        echo ""
        warn "Not healthy after ~3 min — model may still be loading on first boot."
        warn "Watch: tail -f $STRATA_LOG   (engine detail: $STRATA_DIR/strata-*.log)"
    fi
}

cmd_stop() {
    load_env
    bridge_forward_stop
    if use_rtx3060_cli; then
        exec bash "$SCRIPT_DIR/rtx3060-12gb.sh" stop "$@"
    fi
    if use_qwen4_cli; then
        exec bash "$SCRIPT_DIR/qwen4.sh" stop "$@"
    fi
    local stopped=0
    if [[ -f "$STRATA_PID_FILE" ]]; then
        local pid
        pid="$(cat "$STRATA_PID_FILE" 2>/dev/null || true)"
        if [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null; then
            info "Stopping Strata (pid $pid) ..."
            kill "$pid" 2>/dev/null || true
            for _ in $(seq 1 15); do
                kill -0 "$pid" 2>/dev/null || { stopped=1; break; }
                sleep 1
            done
            kill -9 "$pid" 2>/dev/null || true
            stopped=1
        fi
        rm -f "$STRATA_PID_FILE"
    fi
    # Fallback: anything still listening on the port (covers servers started by hand).
    if curl -sf "$(strata_base_url)/health" &>/dev/null; then
        warn "Server still responding on $(strata_base_url) — it was started outside strata.sh; stop that process to free port $INFERENCE_PORT."
        return 1
    fi
    [[ "$stopped" == "1" ]] && ok "Strata stopped." || info "Strata is not running."
}

cmd_status() {
    load_env
    if use_rtx3060_cli; then
        exec bash "$SCRIPT_DIR/rtx3060-12gb.sh" status "$@"
    fi
    if use_qwen4_cli; then
        exec bash "$SCRIPT_DIR/qwen4.sh" status "$@"
    fi
    local url models
    url="$(strata_base_url)"
    echo -n "strata ($url): "
    if curl -sf "$url/health" 2>/dev/null | python3 -c "import sys,json; d=json.load(sys.stdin); print(('HEALTHY model=' + str(d.get('model','?')) + ' ctx=' + str(d.get('max_context','?'))) if d.get('loaded') else 'LOADING')" 2>/dev/null; then
        true
    else
        echo -e "${RED}UNREACHABLE${NC}"
    fi
    echo -n "OpenAI endpoint ($url/v1): "
    models="$(strata_curl -sf "$url/v1/models" 2>/dev/null || true)"
    if [[ -n "$models" ]]; then
        echo "$models" | python3 -c "import sys,json; d=json.load(sys.stdin); print(', '.join(m.get('id','?') for m in d.get('data',[])) or 'reachable (no models listed)')" 2>/dev/null \
            || echo "reachable"
    else
        echo -e "${RED}unreachable${NC}"
    fi
}

cmd_logs() {
    load_env
    if use_rtx3060_cli; then
        exec bash "$SCRIPT_DIR/rtx3060-12gb.sh" logs "$@"
    fi
    if use_qwen4_cli; then
        exec bash "$SCRIPT_DIR/qwen4.sh" logs "$@"
    fi
    local tail_n=100
    [[ "${1:-}" == "--tail" && -n "${2:-}" ]] && tail_n="$2"
    if [[ -f "$STRATA_LOG" ]]; then
        tail -n "$tail_n" -f "$STRATA_LOG"
    else
        warn "No wrapper log yet at $STRATA_LOG."
        warn "Strata engine logs live in $STRATA_DIR/strata-*.log (after the first start)."
        ls -t "$STRATA_DIR"/strata-*.log 2>/dev/null | head -5 || true
        exit 1
    fi
}

cmd_update() {
    # The RTX 3060 12GB profile has no Strata git clone — its terminal lives in
    # ~/.local/share/strata/terminal and its 10 GB model was downloaded from the
    # release feed. A git-pull update would clone the wrong (70 GB) Flash-Next
    # tree, so route the CLI flavor to the profile script (no-op refresh).
    load_env
    if use_rtx3060_cli; then
        ok "Strata CLI (RTX 3060 profile) is pinned by scripts/rtx3060-12gb.sh — nothing to update."
        return 0
    fi
    if use_qwen4_cli; then
        ok "Qwen4 is pinned to Strata v0.2.26 by scripts/qwen4-profiles.json."
        return 0
    fi
    ensure_clone
    info "Updating Strata (git pull + ./update.sh, server not started) ..."
    (cd "$STRATA_DIR" && git pull --ff-only || warn "git pull failed — continuing with ./update.sh")
    (cd "$STRATA_DIR" && ./update.sh)
    ok "Strata updated."
}

case "${1:-help}" in
    check)         shift; cmd_check "$@" ;;
    install)       shift; cmd_install "$@" ;;
    start)         shift; cmd_start "$@" ;;
    bridge-start)  load_env; bridge_forward_start ;;
    bridge-stop)   load_env; bridge_forward_stop ;;
    stop)          shift; cmd_stop "$@" ;;
    status)        shift; cmd_status "$@" ;;
    logs)          shift; cmd_logs "$@" ;;
    update)        shift; cmd_update "$@" ;;
    update-cuda)   shift; cmd_update_cuda "$@" ;;
    help|--help|-h|*)
        sed -n '2,/^# ─*$/p' "$0" | sed 's/^# \?//'
        ;;
esac
