#!/usr/bin/env bash
# OpenMonoAgent.ai — Qwen4-35B-A3B on a 7940HS "brick" (Radeon 780M iGPU):
# native llama.cpp with Vulkan and the model's own MTP head.
#
# LEGACY / MANUAL ONLY. install.sh does not use this script. Profile
# 7940hs-vulkan (opt-in, --qwen4-profile=7940hs-vulkan) now installs and serves
# through the Docker Vulkan path on the shared llama_vulkan image pin, like
# the automatic 7940hs-vulkan-iq4 row. This script is kept for building the
# row's earlier native llama.cpp commit (the profile's "source_build" block)
# by hand, e.g. to compare against the Docker image.
#
#   qwen4-brick.sh fetch       download the UD-Q4_K_XL shards (sha256 checked)
#   qwen4-brick.sh build       build llama-server at the profile's commit with Vulkan
#   qwen4-brick.sh print-cmd   print the llama-server command (key file path only)
#   qwen4-brick.sh serve       start llama-server in the background (--foreground for a unit)
#   qwen4-brick.sh stop|status|logs
#
# Settings come from the profile: context and slots from "server" (65536, one
# slot), the build and llama-server flags from "source_build" (f16 KV, flash
# attention, MTP draft depth 1, reasoning off). Environment:
#   STRATA_HOST=0.0.0.0     LAN access (default 127.0.0.1, like the Strata rows).
#                           A non-loopback bind needs a key.
#   QWEN4_API_KEY_FILE      file holding the bearer key (0600). Default: the key
#                           in docker/.env is written to a 0600 file under the
#                           state dir. The key never goes on the command line.
#   INFERENCE_PORT          default 7474
#   OPENMONO_MODELS_DIR     models folder (default <repo>/models)
#   QWEN4_LLAMA_SRC         source checkout (default ~/.openmono/llama.cpp-src)
#   QWEN4_LLAMA_BINARY      llama-server to run (default <src>/build/bin/llama-server)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(dirname "$SCRIPT_DIR")"
PROFILES="$SCRIPT_DIR/qwen4-profiles.json"
PROFILE_ID="7940hs-vulkan"
STATE_DIR="${OPENMONO_STATE_DIR:-$HOME/.openmono}"
SRC_DIR="${QWEN4_LLAMA_SRC:-$STATE_DIR/llama.cpp-src}"
BIN="${QWEN4_LLAMA_BINARY:-$SRC_DIR/build/bin/llama-server}"
MODEL_DIR="${OPENMONO_MODELS_DIR:-${QWEN4_MODELS_DIR:-$REPO_DIR/models}}"
PORT="${INFERENCE_PORT:-7474}"
HOST="${STRATA_HOST:-127.0.0.1}"
PIDFILE="$STATE_DIR/qwen4-brick.pid"
LOG="$STATE_DIR/logs/qwen4-brick.log"

info() { printf '[qwen4-brick] %s\n' "$*"; }
warn() { printf '[qwen4-brick] %s\n' "$*" >&2; }
die()  { printf '[qwen4-brick] %s\n' "$*" >&2; exit 1; }
command -v jq >/dev/null 2>&1 || die "jq is required"

profile() { jq -r --arg id "$PROFILE_ID" ".profiles[] | select(.id==\$id) | $1" "$PROFILES"; }

is_loopback() { case "${1:-}" in 127.*|localhost|::1) return 0 ;; *) return 1 ;; esac; }

model_path() {
    local quant
    quant="$(profile '.server.quant')"
    printf '%s/Qwen4-35B-A3B-%s-00001-of-00002.gguf' "$MODEL_DIR" "$quant"
}

# The key file llama-server reads (--api-key-file). Never printed.
key_file() {
    if [[ -n "${QWEN4_API_KEY_FILE:-}" ]]; then
        [[ -s "$QWEN4_API_KEY_FILE" ]] || die "QWEN4_API_KEY_FILE is empty or missing"
        printf '%s' "$QWEN4_API_KEY_FILE"
        return 0
    fi
    local key="" env_file="$REPO_DIR/docker/.env" out="$STATE_DIR/qwen4-brick.key"
    [[ -f "$env_file" ]] && key="$(sed -n 's/^LLAMA_API_KEY=//p' "$env_file" | head -1 || true)"
    if [[ -z "$key" ]]; then
        [[ -s "$out" ]] && { printf '%s' "$out"; return 0; }
        return 0
    fi
    mkdir -p "$STATE_DIR"
    ( umask 077; printf '%s\n' "$key" > "$out" )
    chmod 0600 "$out"
    printf '%s' "$out"
}

build_args() {
    # Echoes one argument per line. $1 = key file path or empty.
    local kf="$1" model ctx slots
    model="$(model_path)"
    ctx="$(profile '.server.context')"
    slots="$(profile '.server.parallel_slots')"
    printf '%s\n' -m "$model" --alias model --host "$HOST" --port "$PORT" -c "$ctx" -np "$slots"
    profile '.source_build.args[]'
    [[ -n "$kf" ]] && printf '%s\n' --api-key-file "$kf"
    return 0
}

cmd_fetch() {
    OPENMONO_QWEN4_PROFILE="$PROFILE_ID" OPENMONO_MODELS_DIR="$MODEL_DIR" bash "$SCRIPT_DIR/qwen4.sh" render >/dev/null
    OPENMONO_QWEN4_PROFILE="$PROFILE_ID" OPENMONO_MODELS_DIR="$MODEL_DIR" bash "$SCRIPT_DIR/qwen4.sh" fetch-weights
}

cmd_build() {
    local repo commit
    repo="$(profile '.source_build.repo')"
    commit="$(profile '.source_build.commit')"
    command -v cmake >/dev/null 2>&1 || die "cmake is required (and the Vulkan headers and glslc: sudo apt install cmake libvulkan-dev glslc)"
    command -v git >/dev/null 2>&1 || die "git is required"
    if [[ ! -d "$SRC_DIR/.git" ]]; then
        mkdir -p "$SRC_DIR"
        git -C "$SRC_DIR" init -q
        git -C "$SRC_DIR" remote add origin "$repo"
    fi
    if [[ "$(git -C "$SRC_DIR" rev-parse HEAD 2>/dev/null || true)" != "$commit" ]]; then
        info "Fetching llama.cpp $commit ($(profile '.source_build.tag'))"
        git -C "$SRC_DIR" fetch --depth 1 origin "$commit"
        git -C "$SRC_DIR" checkout -q "$commit"
    fi
    local -a flags=()
    while IFS= read -r f; do flags+=("$f"); done < <(profile '.source_build.cmake_flags[]')
    info "Building llama-server with Vulkan (several minutes)"
    cmake -S "$SRC_DIR" -B "$SRC_DIR/build" "${flags[@]}"
    cmake --build "$SRC_DIR/build" -j "$(nproc 2>/dev/null || echo 4)" --target llama-server
    [[ -x "$BIN" ]] || die "Build finished but $BIN is missing"
    info "Built $BIN"
}

prepare_run() {
    [[ "$(profile '.id')" == "$PROFILE_ID" ]] || die "Profile $PROFILE_ID is missing from $PROFILES"
    local kf
    kf="$(key_file)"
    if ! is_loopback "$HOST" && [[ -z "$kf" ]]; then
        die "Binding $HOST needs an API key. Set QWEN4_API_KEY_FILE, or LLAMA_API_KEY in docker/.env (openmono setup writes it). Default bind is 127.0.0.1."
    fi
    KEY_PATH="$kf"
}

cmd_print_cmd() {
    prepare_run
    local -a argv=()
    while IFS= read -r a; do argv+=("$a"); done < <(build_args "$KEY_PATH")
    printf '%s' "$BIN"
    printf ' %q' "${argv[@]}"
    printf '\n'
}

cmd_serve() {
    local foreground=0
    [[ "${1:-}" == "--foreground" ]] && foreground=1
    prepare_run
    [[ -x "$BIN" ]] || die "No llama-server at $BIN. Run: bash scripts/qwen4-brick.sh build"
    [[ -f "$(model_path)" ]] || die "No model at $(model_path). Run: bash scripts/qwen4-brick.sh fetch"
    local -a argv=()
    while IFS= read -r a; do argv+=("$a"); done < <(build_args "$KEY_PATH")
    local k v
    while IFS=$'\t' read -r k v; do
        [[ -n "$k" ]] && export "$k=$v"
    done < <(profile '(.source_build.env // {}) | to_entries[] | [.key, .value] | @tsv')
    if [[ "$foreground" == "1" ]]; then
        exec "$BIN" "${argv[@]}"
    fi
    if [[ -f "$PIDFILE" ]] && kill -0 "$(cat "$PIDFILE")" 2>/dev/null; then
        info "Already running (pid $(cat "$PIDFILE"))"
        return 0
    fi
    mkdir -p "$(dirname "$LOG")"
    setsid nohup "$BIN" "${argv[@]}" >"$LOG" 2>&1 < /dev/null &
    echo $! > "$PIDFILE"
    info "Started llama-server (pid $(cat "$PIDFILE")) on ${HOST}:${PORT}. Log: $LOG"
    local i
    for i in $(seq 1 150); do
        curl -sf -m 3 "http://127.0.0.1:${PORT}/health" 2>/dev/null | grep -q '"ok"' && { info "Ready"; return 0; }
        kill -0 "$(cat "$PIDFILE")" 2>/dev/null || { tail -n 20 "$LOG" >&2; die "llama-server exited. See $LOG"; }
        sleep 2
    done
    die "llama-server did not become healthy in 5 minutes. See $LOG"
}

cmd_stop() {
    if [[ -f "$PIDFILE" ]] && kill -0 "$(cat "$PIDFILE")" 2>/dev/null; then
        kill "$(cat "$PIDFILE")"
        rm -f "$PIDFILE"
        info "Stopped"
    else
        rm -f "$PIDFILE"
        info "Not running"
    fi
}

cmd_status() {
    if [[ -f "$PIDFILE" ]] && kill -0 "$(cat "$PIDFILE")" 2>/dev/null; then
        info "running (pid $(cat "$PIDFILE")), $(curl -s -m 3 "http://127.0.0.1:${PORT}/health" 2>/dev/null || echo 'no health answer')"
    else
        info "not running"
    fi
}

cmd_logs() { tail -n "${2:-100}" "$LOG" 2>/dev/null || info "no log yet"; }

case "${1:-help}" in
    fetch)     cmd_fetch ;;
    build)     cmd_build ;;
    print-cmd) cmd_print_cmd ;;
    serve|start) shift; cmd_serve "$@" ;;
    stop)      cmd_stop ;;
    status)    cmd_status ;;
    logs)      cmd_logs "$@" ;;
    help|--help|-h|*) sed -n '2,/^set -euo pipefail$/p' "$0" | sed 's/^# \?//' ;;
esac
