#!/usr/bin/env bash
# OpenMonoAgent.ai Muse Glimmer 1.5 30B serve path.
# Linux serves it from the upstream llama.cpp server image in Docker Compose
# (write-override generates docker/docker-compose.override.yml); macOS keeps a
# host-native Metal llama-server built at the pinned commit, because DFlash-2
# needs --spec-type draft-dflash2. Production bind is loopback and a key is
# required for a non-loopback bind, matching the rest of the repo.
#
#   glimmer.sh decide|detect|fetch|build|print-cmd|serve|stop|status|logs
#   glimmer.sh runtime|print-override|write-override   Docker runtime helpers
#   glimmer.sh stop-host      stop any host-native Glimmer llama-server
#   glimmer.sh rocm-guard     refuse ROCm when CWSR is on and MES is below 150
#   glimmer.sh prepare        fetch weights (and build llama-server on macOS)
#
# Vision: the mmproj projector is downloaded and loaded with --mmproj by default.
# Turn it off with --no-vision, OPENMONO_VISION_ENABLED=0, or --vision=off at setup
# (OPENMONO_VISION=off). An install that recorded OPENMONO_VISION_ENABLED=0 in
# docker/.env stays off until setup runs again or the variable is set to 1.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(dirname "$SCRIPT_DIR")"
PROFILES="$SCRIPT_DIR/glimmer-profiles.json"
TIER_SH="$SCRIPT_DIR/hardware-tier.sh"
STATE_DIR="${OPENMONO_STATE_DIR:-$HOME/.openmono}"
SRC_DIR="${GLIMMER_LLAMA_SRC:-$STATE_DIR/llama.cpp-glimmer-src}"
BIN="${GLIMMER_LLAMA_BINARY:-$SRC_DIR/build/bin/llama-server}"
MODEL_DIR="${OPENMONO_MODELS_DIR:-$REPO_DIR/models}"
# Port: INFERENCE_PORT from the environment, else the applied docker/.env value,
# else settings.json inference.port, else the repo default 7474.
glimmer_settings_file() {
    printf '%s' "${OPENMONO_SETTINGS_FILE:-$(_omc="$HOME/.openmono-config"; [[ -f "$_omc/settings.json" ]] || _omc="$HOME/.openmono"; printf %s "$_omc")/settings.json}"
}
resolve_port() {
    local p="${INFERENCE_PORT:-}" env_file="${OPENMONO_DOCKER_ENV:-$REPO_DIR/docker/.env}" settings
    if [[ -z "$p" && -f "$env_file" ]]; then
        p="$(sed -n 's/^INFERENCE_PORT=//p' "$env_file" | head -1 | tr -d '[:space:]' | tr -d '"' | tr -d "'" || true)"
    fi
    if [[ -z "$p" ]]; then
        settings="$(glimmer_settings_file)"
        if [[ -f "$settings" ]]; then
            p="$(jq -r '.inference.port // empty' "$settings" 2>/dev/null || true)"
        fi
    fi
    [[ "$p" =~ ^[0-9]+$ ]] || p=7474
    printf '%s' "$p"
}
PORT="$(resolve_port)"
HOST="${STRATA_HOST:-${INFERENCE_BIND:-127.0.0.1}}"
# Host-native fallback on Linux (GLIMMER_RUNTIME=native): a loopback-only bind is
# unreachable from the Caddy gateway container, whose host.docker.internal maps to
# the docker bridge address, and answers 502. Bind all interfaces there instead.
# Only with a key: a non-loopback bind without one is refused. macOS keeps
# loopback (Docker Desktop reaches host loopback).
if [[ -z "${STRATA_HOST:-}${INFERENCE_BIND:-}" && "${GLIMMER_RUNTIME:-}" == "native" && "$(uname -s 2>/dev/null)" == "Linux" ]] \
    && { [[ -n "${GLIMMER_API_KEY_FILE:-${QWEN4_API_KEY_FILE:-}}" ]] || grep -qE '^LLAMA_API_KEY=[^[:space:]]' "$REPO_DIR/docker/.env" 2>/dev/null || [[ -s "$STATE_DIR/glimmer.key" ]]; }; then
    HOST="0.0.0.0"
fi
PIDFILE="$STATE_DIR/glimmer.pid"
PIDFILE2="$STATE_DIR/glimmer-gpu1.pid"
LOG="$STATE_DIR/logs/glimmer.log"

info() { printf '[glimmer] %s\n' "$*"; }
warn() { printf '[glimmer] %s\n' "$*" >&2; }
die()  { printf '[glimmer] %s\n' "$*" >&2; exit 1; }
command -v jq >/dev/null 2>&1 || die "jq is required"
command -v python3 >/dev/null 2>&1 || die "python3 is required"

is_loopback() { case "${1:-}" in 127.*|localhost|::1) return 0 ;; *) return 1 ;; esac; }

decision() {
    if [[ -n "${GLIMMER_DECISION_FILE:-}" && -f "$GLIMMER_DECISION_FILE" ]]; then
        cat "$GLIMMER_DECISION_FILE"
        return
    fi
    bash "$TIER_SH" decide
}

profile_id() { decision | jq -r '.profile_id'; }

profile() {
    local id
    id="$(profile_id)"
    jq -r --arg id "$id" ".profiles[] | select(.id==\$id) | $1" "$PROFILES"
}

weights_name() { jq -r '.artifacts.weights.name' "$PROFILES"; }
drafter_name() { jq -r '.artifacts.drafter.name' "$PROFILES"; }
weights_sha() { jq -r '.artifacts.weights.sha256' "$PROFILES"; }
drafter_sha() { jq -r '.artifacts.drafter.sha256' "$PROFILES"; }
mmproj_name() { jq -r '.artifacts.mmproj.name // empty' "$PROFILES"; }
mmproj_sha() { jq -r '.artifacts.mmproj.sha256 // empty' "$PROFILES"; }
hf_repo() { jq -r '.artifacts.hf_repo' "$PROFILES"; }
hf_rev() { jq -r '.artifacts.hf_revision' "$PROFILES"; }

model_path() { printf '%s/%s' "$MODEL_DIR" "$(weights_name)"; }
drafter_path() { printf '%s/%s' "$MODEL_DIR" "$(drafter_name)"; }
mmproj_path() { printf '%s/%s' "$MODEL_DIR" "$(mmproj_name)"; }

# Vision is on unless --no-vision was passed, OPENMONO_VISION_ENABLED (environment,
# else docker/.env) is 0/false/no/off, or OPENMONO_VISION (--vision=off at setup) is
# no/off. Reading docker/.env keeps a recorded choice across plain restarts.
is_off() { case "${1,,}" in 0|false|no|off) return 0 ;; *) return 1 ;; esac; }
vision_enabled() {
    [[ "${GLIMMER_NO_VISION:-0}" == "1" ]] && return 1
    [[ -n "$(mmproj_name)" ]] || return 1
    local v="${OPENMONO_VISION_ENABLED:-}" env_file="${OPENMONO_DOCKER_ENV:-$REPO_DIR/docker/.env}"
    if [[ -z "$v" && -f "$env_file" ]]; then
        v="$(sed -n 's/^OPENMONO_VISION_ENABLED=//p' "$env_file" | head -1 | tr -d '[:space:]' | tr -d '"' | tr -d "'" || true)"
    fi
    if [[ -n "$v" ]] && is_off "$v"; then return 1; fi
    if [[ -n "${OPENMONO_VISION:-}" ]] && is_off "$OPENMONO_VISION"; then return 1; fi
    return 0
}

key_file() {
    if [[ -n "${GLIMMER_API_KEY_FILE:-${QWEN4_API_KEY_FILE:-}}" ]]; then
        local kf="${GLIMMER_API_KEY_FILE:-$QWEN4_API_KEY_FILE}"
        [[ -s "$kf" ]] || die "API key file is empty or missing"
        printf '%s' "$kf"
        return 0
    fi
    local key="" env_file="$REPO_DIR/docker/.env" out="$STATE_DIR/glimmer.key"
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

sha_ok() {
    local file="$1" expect="$2"
    [[ -f "$file" ]] || return 1
    local got
    got="$(sha256sum "$file" | awk '{print $1}')"
    [[ "$got" == "$expect" ]]
}

fetch_one() {
    local url="$1" dest="$2" sha="$3"
    mkdir -p "$(dirname "$dest")"
    if [[ -f "$dest" ]] && sha_ok "$dest" "$sha"; then
        info "Already present: $(basename "$dest")"
        return 0
    fi
    info "Downloading $(basename "$dest")"
    curl -fL --retry 4 --retry-delay 4 -o "$dest.partial" "$url"
    mv "$dest.partial" "$dest"
    sha_ok "$dest" "$sha" || { rm -f "$dest"; die "sha256 mismatch for $(basename "$dest")"; }
}

cmd_fetch() {
    local base="https://huggingface.co/$(hf_repo)/resolve/$(hf_rev)"
    fetch_one "$base/$(weights_name)" "$(model_path)" "$(weights_sha)"
    fetch_one "$base/$(drafter_name)" "$(drafter_path)" "$(drafter_sha)"
    if vision_enabled; then
        fetch_one "$base/$(mmproj_name)" "$(mmproj_path)" "$(mmproj_sha)"
    else
        info "Vision disabled: skipping the mmproj projector"
    fi
}

cmake_flags_for() {
    local id="$1"
    jq -r --arg id "$id" '.profiles[] | select(.id==$id) | .cmake_flags[]' "$PROFILES"
}

cuda_arch_for_build() {
    local arch
    arch="$(decision | jq -r '.cuda_arch // empty')"
    if [[ -z "$arch" || "$arch" == "null" ]]; then
        arch="$(profile '.server.cuda_arch')"
    fi
    if [[ -z "$arch" || "$arch" == "null" ]]; then
        arch="86"
    fi
    printf '%s' "$arch"
}

resolved_cmake_flags() {
    local id="$1" arch f
    id="${id:-$(profile_id)}"
    arch="$(cuda_arch_for_build)"
    while IFS= read -r f; do
        if [[ "$f" == -DCMAKE_CUDA_ARCHITECTURES=* ]]; then
            printf '%s\n' "-DCMAKE_CUDA_ARCHITECTURES=${arch}"
        else
            printf '%s\n' "$f"
        fi
    done < <(cmake_flags_for "$id")
}

cmd_print_cmake() {
    resolved_cmake_flags "$(profile_id)"
}

# CUDA 12.x with GCC 13+ on x86_64 Linux: ggml-cuda includes the host AMX
# intrinsics header, whose tile builtins GCC 13 only declares when AMX-TILE is
# enabled, so nvcc fails in amxtileintrin.h. Defining the include guard skips
# that header. Prints the CUDAFLAGS value to use; keeps user flags and never
# duplicates the define. GLIMMER_BUILD_* / GLIMMER_NVCC_VERSION /
# GLIMMER_GCC_VERSION / GLIMMER_AMX_HEADER override detection for tests.
amx_guard_flag="-D_AMXTILEINTRIN_H_INCLUDED"
cuda_amx_guard_needed() {
    local cuda="$1" os arch nvcc_ver gcc_ver major
    [[ "$cuda" == "1" ]] || return 1
    os="${GLIMMER_BUILD_OS:-$(uname -s 2>/dev/null || true)}"
    arch="${GLIMMER_BUILD_ARCH:-$(uname -m 2>/dev/null || true)}"
    [[ "$os" == "Linux" && "$arch" == "x86_64" ]] || return 1
    if [[ -n "${GLIMMER_NVCC_VERSION:-}" ]]; then
        nvcc_ver="${GLIMMER_NVCC_VERSION%%.*}"
    else
        command -v nvcc >/dev/null 2>&1 || return 1
        nvcc_ver="$(nvcc --version 2>/dev/null | sed -n 's/.*release \([0-9][0-9]*\)\..*/\1/p' | head -1)"
    fi
    [[ "$nvcc_ver" == "12" ]] || return 1
    gcc_ver="${GLIMMER_GCC_VERSION:-$(gcc -dumpfullversion -dumpversion 2>/dev/null || true)}"
    major="${gcc_ver%%.*}"
    if [[ "$major" =~ ^[0-9]+$ ]] && (( major >= 13 )); then return 0; fi
    [[ "${GLIMMER_AMX_HEADER:-auto}" == "1" ]] && return 0
    [[ "${GLIMMER_AMX_HEADER:-auto}" == "0" ]] && return 1
    local h
    for h in /usr/lib/gcc/*/*/include/amxtileintrin.h; do
        [[ -f "$h" ]] && return 0
    done
    return 1
}
cuda_flags_with_amx_guard() {
    local cuda="$1" flags="${CUDAFLAGS:-}"
    if cuda_amx_guard_needed "$cuda"; then
        case " $flags " in
            *" $amx_guard_flag "*) ;;
            *) flags="${flags:+$flags }$amx_guard_flag" ;;
        esac
    fi
    printf '%s' "$flags"
}

cmd_build() {
    local repo commit id
    repo="$(jq -r '.llama_cpp_repo' "$PROFILES")"
    commit="$(jq -r '.llama_cpp_commit' "$PROFILES")"
    id="$(profile_id)"
    command -v cmake >/dev/null 2>&1 || die "cmake is required"
    command -v git >/dev/null 2>&1 || die "git is required"
    if [[ ! -d "$SRC_DIR/.git" ]]; then
        mkdir -p "$SRC_DIR"
        git -C "$SRC_DIR" init -q
        git -C "$SRC_DIR" remote add origin "$repo"
    fi
    if [[ "$(git -C "$SRC_DIR" rev-parse HEAD 2>/dev/null || true)" != "$commit" ]]; then
        info "Fetching llama.cpp $commit"
        git -C "$SRC_DIR" fetch --depth 1 origin "$commit"
        git -C "$SRC_DIR" checkout -q "$commit"
    fi
    local -a flags=(-S "$SRC_DIR" -B "$SRC_DIR/build" -DCMAKE_BUILD_TYPE=Release)
    local f
    while IFS= read -r f; do flags+=("$f"); done < <(resolved_cmake_flags "$id")
    info "Building llama-server for profile $id (CUDA arch $(cuda_arch_for_build))"
    local cuda=0
    for f in "${flags[@]}"; do [[ "$f" == "-DGGML_CUDA=ON" ]] && cuda=1; done
    CUDAFLAGS="$(cuda_flags_with_amx_guard "$cuda")" cmake "${flags[@]}"
    cmake --build "$SRC_DIR/build" -j "$(nproc 2>/dev/null || echo 4)" --target llama-server
    [[ -x "$BIN" ]] || die "Build finished but $BIN is missing"
    if ! "$BIN" --help 2>&1 | grep -q 'draft-dflash2'; then
        die "llama-server at $BIN does not list draft-dflash2. Rebuild at $commit."
    fi
    info "Built $BIN"
}

mes_firmware_version() {
    if [[ -n "${GLIMMER_MOCK_MES:-}" ]]; then
        printf '%s' "$GLIMMER_MOCK_MES"
        return
    fi
    local f
    for f in /sys/kernel/debug/dri/0/amdgpu_firmware_info /sys/kernel/debug/dri/1/amdgpu_firmware_info; do
        if [[ -r "$f" ]]; then
            awk '/MES feature version|MES FEATURE/{print $NF; exit}' "$f" && return
        fi
    done
    printf '%s' ""
}

mes_firmware_decimal() {
    local raw
    raw="$(mes_firmware_version)"
    raw="${raw//$'\r'/}"
    raw="${raw//[[:space:]]/}"
    if [[ -z "$raw" ]]; then
        printf '%s' ""
        return
    fi
    if [[ "$raw" =~ ^0[xX][0-9a-fA-F]+$ ]]; then
        printf '%d' "$((raw))"
        return
    fi
    printf '%s' "$raw" | tr -dc '0-9'
}

cwsr_enable_value() {
    if [[ -n "${GLIMMER_MOCK_CWSR:-}" ]]; then
        printf '%s' "$GLIMMER_MOCK_CWSR"
        return
    fi
    if [[ -r /sys/module/amdgpu/parameters/cwsr_enable ]]; then
        tr -dc '0-9' < /sys/module/amdgpu/parameters/cwsr_enable
        return
    fi
    printf '%s' ""
}

pid_is_live() {
    local f="$1"
    [[ -f "$f" ]] && kill -0 "$(cat "$f")" 2>/dev/null
}

process_cmdline() {
    local pid="$1"
    if [[ -r "/proc/$pid/cmdline" ]]; then
        tr '\0' ' ' < "/proc/$pid/cmdline"
    fi
}

process_environ() {
    local pid="$1"
    if [[ -r "/proc/$pid/environ" ]]; then
        tr '\0' '\n' < "/proc/$pid/environ"
    fi
}

llama_server_pids() {
    pgrep -f '[l]lama-server' 2>/dev/null || true
}

vulkan_llama_server_running() {
    local pid cmd env
    if pid_is_live "$PIDFILE"; then
        return 0
    fi
    while IFS= read -r pid; do
        [[ "$pid" =~ ^[0-9]+$ ]] || continue
        cmd="$(process_cmdline "$pid")"
        env="$(process_environ "$pid")"
        if grep -qi 'vulkan' <<<"$cmd" || grep -q 'GGML_VK_ALLOW_GRAPHICS_QUEUE=' <<<"$env"; then
            return 0
        fi
        if [[ -n "${BIN:-}" && "$cmd" == *"$BIN"* ]]; then
            if grep -q 'GGML_VULKAN\|vulkan' <<<"$cmd$env" || [[ "$(profile_id 2>/dev/null || true)" == "7940hs-vulkan" ]]; then
                return 0
            fi
        fi
    done < <(llama_server_pids)
    return 1
}

vulkan_server_running() {
    vulkan_llama_server_running
}

muse_inference_running() {
    pgrep -f '[m]use-inference' >/dev/null 2>&1
}

cmd_rocm_guard() {
    local cwsr mes
    cwsr="$(cwsr_enable_value)"
    mes="$(mes_firmware_decimal)"
    if vulkan_server_running; then
        die "Do not start the ROCm engine while llama.cpp Vulkan is serving on the same iGPU. An MES reset takes both down."
    fi
    if [[ "$cwsr" == "1" ]]; then
        if [[ -z "$mes" || "$mes" -lt 150 ]]; then
            die "ROCm muse-inference refused: /sys/module/amdgpu/parameters/cwsr_enable is 1 and MES firmware is ${mes:-unknown} (need 0 when MES is below 150). Add amdgpu.cwsr_enable=0 to GRUB_CMDLINE_LINUX_DEFAULT, run update-grub, reboot, then confirm the sysfs value prints 0."
        fi
    fi
    if [[ "$cwsr" != "0" && "$cwsr" != "1" ]]; then
        warn "Could not read cwsr_enable. ROCm start still requires the Vulkan server to be stopped."
    fi
    info "ROCm guard passed (cwsr_enable=${cwsr:-unknown}, MES=${mes:-unknown})"
}

cmd_muse_inference_guard() {
    local allowed
    allowed="$(decision | jq -r '.muse_inference_allowed')"
    if [[ "$allowed" != "true" ]]; then
        die "muse-inference needs NVIDIA SM80 or newer. This machine is below SM80, so OpenMonoAgent.ai uses llama.cpp built for the GPU arch."
    fi
}

build_args() {
    local kf="$1" gpu_index="${2:-}" port="${3:-$PORT}"
    local id ctx slots n draft kv
    id="$(profile_id)"
    ctx="$(profile '.server.context')"
    slots="$(profile '.server.parallel_slots')"
    n="$(profile '.server.ngl')"
    draft="$(profile '.server.spec_draft_n_max')"
    kv="$(profile '.server.kv')"
    printf '%s\n' -m "$(model_path)" -md "$(drafter_path)" \
        --spec-type draft-dflash2 --spec-draft-n-max "$draft" \
        --alias muse-glimmer-1.5-ud-q4kxl --host "$HOST" --port "$port" \
        -ngl "$n" -c "$ctx" -np "$slots" -fa on --jinja
    if [[ "$kv" == "q8_0" ]]; then
        printf '%s\n' -ctk q8_0 -ctv q8_0
    fi
    if [[ "$(profile '.server.kv_unified')" == "true" ]]; then
        printf '%s\n' --kv-unified
    fi
    if [[ "$(profile '.server.ubatch')" != "null" && -n "$(profile '.server.ubatch')" ]]; then
        printf '%s\n' -ub "$(profile '.server.ubatch')" -b "$(profile '.server.batch')"
    fi
    printf '%s\n' --temp 1.0 --top-p 0.95 --top-k 64 --min-p 0.0
    local effort
    effort="$(profile '.client.reasoning_effort')"
    if [[ -n "${OPENMONO_REASONING_EFFORT:-}" ]]; then
        effort="$OPENMONO_REASONING_EFFORT"
    fi
    [[ -n "$effort" && "$effort" != "null" ]] && printf '%s\n' --reasoning-effort "$effort"
    [[ -n "$kf" ]] && printf '%s\n' --api-key-file "$kf"
    if vision_enabled; then
        if [[ "${GLIMMER_PRINT_ONLY:-0}" == "1" || -f "$(mmproj_path)" ]]; then
            printf '%s\n' --mmproj "$(mmproj_path)"
        else
            warn "Vision projector missing at $(mmproj_path); starting without --mmproj. Run: bash scripts/glimmer.sh fetch"
        fi
    fi
    return 0
}

# ── Runtime: Docker Compose on Linux, host-native llama-server on macOS ──────
# Linux serves Glimmer from the upstream llama.cpp server images pinned at or
# past the validated build (b13547), so the container lifecycle (logs -f, stop,
# start, status, uninstall, restart policy) is the same as the other Docker
# llama-server backends and nothing is compiled on the host. macOS keeps the
# host-native Metal build. GLIMMER_RUNTIME=docker|native overrides (tests).
DOCKER_DIR="$REPO_DIR/docker"
OVERRIDE_FILE="$DOCKER_DIR/docker-compose.override.yml"
GLIMMER_DOCKER_BUILD="${GLIMMER_DOCKER_BUILD:-b13559}"
GLIMMER_IMAGE_VULKAN="ghcr.io/ggml-org/llama.cpp:server-vulkan-${GLIMMER_DOCKER_BUILD}"
# The CUDA 12 image: its default arch list keeps 70-virtual PTX, so Volta runs
# on it. The CUDA 13 images (server-cuda13) start at 75 and drop Volta.
GLIMMER_IMAGE_CUDA="ghcr.io/ggml-org/llama.cpp:server-cuda-${GLIMMER_DOCKER_BUILD}"
GPU1_CONTAINER="llama-server-glimmer-gpu1"

glimmer_runtime() {
    case "${GLIMMER_RUNTIME:-}" in
        docker|native) printf '%s' "$GLIMMER_RUNTIME"; return ;;
    esac
    if [[ "$(uname -s 2>/dev/null)" == "Darwin" ]]; then printf 'native'; else printf 'docker'; fi
}

docker_image() {
    if [[ -n "${GLIMMER_LLAMA_IMAGE:-}" ]]; then printf '%s' "$GLIMMER_LLAMA_IMAGE"; return; fi
    if [[ "$(profile_id)" == "7940hs-vulkan" ]]; then printf '%s' "$GLIMMER_IMAGE_VULKAN"; else printf '%s' "$GLIMMER_IMAGE_CUDA"; fi
}

compose_glimmer() {
    ( cd "$DOCKER_DIR" && docker compose "$@" )
}

# Mirror docker/.env LLAMA_API_KEY into docker/.llama-api-key, the file the
# llama_api_key compose secret mounts into llama-server and the Caddy gateway.
sync_key_file() {
    if ! declare -F om_llama_key_file_sync >/dev/null 2>&1; then
        # shellcheck source=scripts/lib/llama-key.sh
        source "$SCRIPT_DIR/lib/llama-key.sh"
    fi
    om_llama_key_file_sync "$DOCKER_DIR" || warn "Could not sync docker/.llama-api-key from LLAMA_API_KEY"
}

# llama-server arguments for the compose override, container paths, one per line.
docker_command_lines() {
    local ctx slots n draft kv effort
    ctx="$(profile '.server.context')"
    slots="$(profile '.server.parallel_slots')"
    n="$(profile '.server.ngl')"
    draft="$(profile '.server.spec_draft_n_max')"
    kv="$(profile '.server.kv')"
    printf '%s\n' --model "/models/$(weights_name)" \
        --model-draft "/models/$(drafter_name)" \
        --spec-type draft-dflash2 --spec-draft-n-max "$draft" \
        --alias muse-glimmer-1.5-ud-q4kxl --host 0.0.0.0 --port 7474 \
        -ngl "$n" -c "$ctx" -np "$slots" -fa on --jinja
    if [[ "$kv" == "q8_0" ]]; then
        printf '%s\n' -ctk q8_0 -ctv q8_0
    fi
    if [[ "$(profile '.server.kv_unified')" == "true" ]]; then
        printf '%s\n' --kv-unified
    fi
    if [[ "$(profile '.server.ubatch')" != "null" && -n "$(profile '.server.ubatch')" ]]; then
        printf '%s\n' -ub "$(profile '.server.ubatch')" -b "$(profile '.server.batch')"
    fi
    printf '%s\n' --temp 1.0 --top-p 0.95 --top-k 64 --min-p 0.0
    effort="$(profile '.client.reasoning_effort')"
    [[ -n "${OPENMONO_REASONING_EFFORT:-}" ]] && effort="$OPENMONO_REASONING_EFFORT"
    [[ -n "$effort" && "$effort" != "null" ]] && printf '%s\n' --reasoning-effort "$effort"
    if vision_enabled; then
        if [[ -f "$(mmproj_path)" || "${GLIMMER_PRINT_ONLY:-0}" == "1" ]]; then
            printf '%s\n' --mmproj "/models/$(mmproj_name)"
        else
            warn "Vision projector missing at $(mmproj_path); starting without --mmproj. Run: bash scripts/glimmer.sh fetch"
        fi
    fi
    return 0
}

# Emit each llama-server argument as a double-quoted YAML list item so Docker
# Compose validates numeric and boolean arguments (ports, sizes, floats, "on")
# as strings instead of YAML numbers/booleans.
docker_command_yaml() {
    local line
    while IFS= read -r line; do
        line="${line//\\/\\\\}"
        line="${line//\"/\\\"}"
        printf '      - "%s"\n' "$line"
    done < <(docker_command_lines)
}

# Device access and profile environment for one service. $1 = GPU index for a
# replica, empty for a single server that may use every GPU.
docker_device_lines() {
    local gpu="${1:-}" id env_json k v
    id="$(profile_id)"
    if [[ "$id" == "7940hs-vulkan" ]]; then
        cat <<'YAML'
    devices:
      - /dev/dri:/dev/dri
    group_add:
      - "44"
      - "109"
    shm_size: "4gb"
YAML
    fi
    printf '    environment:\n'
    printf '      - LD_LIBRARY_PATH=/app\n'
    printf '      - LLAMA_ARG_API_KEY_FILE=/run/secrets/llama_api_key\n'
    if [[ "$id" == "7940hs-vulkan" ]]; then
        printf '      - GGML_VULKAN_DEVICE=0\n'
        printf '      - RADV_PERFTEST=compute\n'
    else
        printf '      - NVIDIA_DRIVER_CAPABILITIES=compute,utility\n'
    fi
    env_json="$(jq -c --arg id "$id" '.profiles[] | select(.id==$id) | .env // {}' "$PROFILES")"
    while IFS=$'\t' read -r k v; do
        [[ -n "$k" ]] && printf '      - %s=%s\n' "$k" "$v"
    done < <(jq -r 'to_entries[] | [.key, .value] | @tsv' <<<"$env_json")
    if [[ "$id" != "7940hs-vulkan" && -z "$gpu" ]]; then
        cat <<'YAML'
    deploy:
      resources:
        reservations:
          devices:
            - driver: nvidia
              count: all
              capabilities: [gpu]
YAML
    elif [[ "$id" != "7940hs-vulkan" ]]; then
        cat <<YAML
    deploy:
      resources:
        reservations:
          devices:
            - driver: nvidia
              device_ids: ["${gpu}"]
              capabilities: [gpu]
YAML
    fi
}

# Docker model symlink handling. A bind mount of MODEL_DIR at /models cannot
# follow a symlink inside MODEL_DIR whose target lives outside it (the target
# path does not exist in the container), so llama-server crash-loops. For each
# required file that is such a symlink, mount the resolved real file directly
# at /models/<name>:ro, which overlays the dangling link without copying it.
# Broken symlinks and missing files fail before Docker starts.
# Sets DOCKER_MODEL_FILE_MOUNTS to the extra "- src:/models/name:ro" lines.
DOCKER_MODEL_FILE_MOUNTS=""
docker_check_model_files() {
    local label path name real models_real mounts=""
    models_real="$(readlink -f "$MODEL_DIR" 2>/dev/null || printf '%s' "$MODEL_DIR")"
    local -a entries=("weights:$(model_path)" "drafter:$(drafter_path)")
    if vision_enabled && [[ -n "$(mmproj_name)" ]]; then
        entries+=("mmproj:$(mmproj_path)")
    fi
    for label in "${entries[@]}"; do
        path="${label#*:}"; label="${label%%:*}"
        name="$(basename "$path")"
        if [[ -L "$path" && ! -e "$path" ]]; then
            die "Glimmer ${label} is a broken symlink: ${path} -> $(readlink "$path"). Fix or remove it, then run: bash scripts/glimmer.sh fetch"
        fi
        if [[ ! -f "$path" ]]; then
            die "No Glimmer ${label} at ${path}. Run: bash scripts/glimmer.sh fetch"
        fi
        if [[ -L "$path" ]]; then
            real="$(readlink -f "$path")"
            case "$real" in
                "$models_real"/*) ;;
                *)
                    [[ -f "$real" ]] || die "Glimmer ${label} symlink ${path} does not resolve to a file"
                    mounts+="$(printf '      - "%s:/models/%s:ro"' "$real" "$name")"
                    ;;
            esac
        fi
    done
    DOCKER_MODEL_FILE_MOUNTS="$(printf '%s\n' "${mounts[@]+"${mounts[@]}"}")"
    [[ -n "$DOCKER_MODEL_FILE_MOUNTS" ]] || DOCKER_MODEL_FILE_MOUNTS=""
}

docker_models_volume_lines() {
    # The base compose file mounts ../models at /models. A custom models
    # directory replaces that mount. Files symlinked outside MODEL_DIR are
    # mounted individually from their resolved real path.
    local extra="${DOCKER_MODEL_FILE_MOUNTS:-}"
    if [[ "$MODEL_DIR" != "$REPO_DIR/models" ]]; then
        printf '    volumes: !override\n      - "%s:/models:ro"\n' "$MODEL_DIR"
        if [[ -n "$extra" ]]; then printf '%s\n' "$extra"; fi
    elif [[ -n "$extra" ]]; then
        printf '    volumes:\n      - ../models:/models:ro\n%s\n' "$extra"
    fi
}

# Prints docker-compose.override.yml for the selected Glimmer profile.
cmd_print_override() {
    local id image replicas
    docker_check_model_files
    id="$(profile_id)"
    image="$(docker_image)"
    replicas="$(replica_count)"
    cat <<YAML
# Muse Glimmer 1.5 30B configuration (generated by scripts/glimmer.sh, profile ${id})
# Linux serves Glimmer from the upstream llama.cpp server image in Docker Compose.
# Regenerated by setup and by each start, so vision on/off and the profile stay current.
services:
  llama-server:
    image: \${LLAMA_IMAGE:-${image}}
    restart: unless-stopped
    command:
$(docker_command_yaml)
YAML
    docker_device_lines "$([[ "$replicas" == "2" ]] && echo 0)"
    docker_models_volume_lines
    printf '    secrets:\n      - llama_api_key\n'
    if [[ "$replicas" == "2" ]]; then
        cat <<YAML
  # Second replica on GPU 1, published on INFERENCE_PORT+10. The agent and the
  # gateway use the GPU 0 replica (llama-server).
  llama-server-gpu1:
    image: \${LLAMA_IMAGE:-${image}}
    container_name: ${GPU1_CONTAINER}
    profiles: ["full", "server"]
    restart: unless-stopped
    command:
$(docker_command_yaml)
YAML
        docker_device_lines 1
        if [[ "$MODEL_DIR" == "$REPO_DIR/models" && -z "${DOCKER_MODEL_FILE_MOUNTS:-}" ]]; then
            printf '    volumes:\n      - ../models:/models:ro\n'
        else
            docker_models_volume_lines
        fi
        cat <<YAML
    ports:
      - "\${INFERENCE_BIND:-127.0.0.1}:$((PORT + 10)):7474"
    secrets:
      - llama_api_key
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:7474/health"]
      interval: 10s
      timeout: 5s
      retries: 10
      start_period: 30s
YAML
    fi
}

cmd_write_override() {
    local out="${1:-$OVERRIDE_FILE}" tmp
    mkdir -p "$(dirname "$out")"
    tmp="$(mktemp "${out}.tmp.XXXXXX")"
    if cmd_print_override > "$tmp"; then
        mv "$tmp" "$out"
        info "Wrote $out (profile $(profile_id), image $(docker_image))"
    else
        rm -f "$tmp"
        die "Could not write $out"
    fi
}

docker_services() {
    printf 'llama-server'
    [[ "$(replica_count)" == "2" ]] && printf ' llama-server-gpu1'
}

docker_wait_healthy() {
    local i port2 tries="${GLIMMER_HEALTH_TRIES:-150}"
    [[ "$tries" =~ ^[0-9]+$ ]] || tries=150
    port2="$((PORT + 10))"
    for i in $(seq 1 "$tries"); do
        if health_ok "$PORT"; then
            if [[ "$(replica_count)" != "2" ]] || health_ok "$port2"; then
                info "Ready"
                return 0
            fi
        fi
        sleep 2
    done
    compose_glimmer logs --tail 20 $(docker_services) >&2 || true
    die "Glimmer llama-server container did not become healthy in 5 minutes. See: openmono logs"
}

cmd_docker_serve() {
    local -a svcs
    command -v docker >/dev/null 2>&1 || die "docker is required for Glimmer on Linux"
    if muse_inference_running; then
        die "Do not start llama.cpp Vulkan while muse-inference is running on the same iGPU. Stop muse-inference first."
    fi
    [[ -f "$(model_path)" ]] || die "No model at $(model_path). Run: bash scripts/glimmer.sh fetch"
    [[ -f "$(drafter_path)" ]] || die "No drafter at $(drafter_path). Run: bash scripts/glimmer.sh fetch"
    # A host-native Glimmer left over from an older install would hold the port.
    stop_host_native quiet
    sync_key_file
    cmd_write_override "$OVERRIDE_FILE" >&2
    read -r -a svcs <<<"$(docker_services)"
    compose_glimmer pull "${svcs[@]}" >/dev/null 2>&1 || warn "Could not pull the Glimmer image; trying the local copy"
    compose_glimmer up -d "${svcs[@]}" || die "docker compose up failed for ${svcs[*]}"
    info "Started Glimmer in Docker (${svcs[*]}) on port ${PORT}"
    docker_wait_healthy
}

cmd_docker_stop() {
    local -a svcs=(llama-server)
    if command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1; then
        docker ps -a --format '{{.Names}}' 2>/dev/null | grep -qx "$GPU1_CONTAINER" && svcs+=(llama-server-gpu1)
        compose_glimmer stop "${svcs[@]}" >/dev/null 2>&1 || true
    fi
    stop_host_native quiet
    info "Stopped"
}

cmd_docker_status() {
    local port2="$((PORT + 10))"
    printf '[glimmer] Docker llama-server (profile %s): %s\n' "$(profile_id)" "$(health_ok "$PORT" && echo "healthy on port ${PORT}" || echo "not healthy on port ${PORT}")"
    if command -v docker >/dev/null 2>&1; then
        compose_glimmer ps $(docker_services) 2>/dev/null || true
    fi
    if [[ "$(replica_count)" == "2" ]]; then
        printf '[glimmer] GPU 1 replica: %s\n' "$(health_ok "$port2" && echo "healthy on port ${port2}" || echo "not healthy on port ${port2}")"
    fi
}

cmd_docker_logs() {
    compose_glimmer logs -f --tail "${2:-100}" $(docker_services)
}

# Stop host-native Glimmer llama-server processes: the pidfiles first, then any
# llama-server started from the Glimmer source build directory or loading the
# Glimmer weights outside a container. Safe when nothing runs, and never touches
# other llama-server processes or a container's llama-server.
host_native_glimmer_pids() {
    local f pid cmd
    for f in "$PIDFILE" "$PIDFILE2" "$HOME/.openmono/glimmer.pid" "$HOME/.openmono/glimmer-gpu1.pid"; do
        if [[ -f "$f" ]]; then
            pid="$(cat "$f" 2>/dev/null || true)"
            if [[ "$pid" =~ ^[0-9]+$ ]] && kill -0 "$pid" 2>/dev/null; then
                cmd="$(process_cmdline "$pid")"
                if [[ -z "$cmd" || "$cmd" == *llama-server* ]]; then printf '%s\n' "$pid"; fi
            fi
        fi
    done
    while IFS= read -r pid; do
        [[ "$pid" =~ ^[0-9]+$ ]] || continue
        cmd="$(process_cmdline "$pid")"
        [[ "$cmd" == *llama-server* ]] || continue
        if [[ "$cmd" == *"$SRC_DIR/"* || "$cmd" == *llama.cpp-glimmer-src* || "$cmd" == *"$(weights_name)"* ]]; then
            # A container's llama-server loads /models/<weights>; leave it to compose.
            if [[ "$cmd" == *" /models/$(weights_name)"* && "$MODEL_DIR" != "/models" ]]; then continue; fi
            if [[ -r "/proc/$pid/cgroup" ]] && grep -qE 'docker|containerd|libpod' "/proc/$pid/cgroup" 2>/dev/null; then continue; fi
            printf '%s\n' "$pid"
        fi
    done < <(llama_server_pids)
}

stop_host_native() {
    local quiet="${1:-}" pid i alive
    local -a pids=()
    mapfile -t pids < <(host_native_glimmer_pids | sort -un)
    for pid in ${pids[@]+"${pids[@]}"}; do
        [[ "$quiet" == "quiet" ]] || info "Stopping host-native Glimmer llama-server (pid $pid)"
        kill "$pid" 2>/dev/null || true
    done
    for i in $(seq 1 20); do
        alive=0
        for pid in ${pids[@]+"${pids[@]}"}; do kill -0 "$pid" 2>/dev/null && alive=1; done
        [[ "$alive" == "0" ]] && break
        sleep 0.5
    done
    for pid in ${pids[@]+"${pids[@]}"}; do kill -0 "$pid" 2>/dev/null && kill -9 "$pid" 2>/dev/null || true; done
    rm -f "$PIDFILE" "$PIDFILE2"
    [[ "$STATE_DIR" == "$HOME/.openmono" ]] || rm -f "$HOME/.openmono/glimmer.pid" "$HOME/.openmono/glimmer-gpu1.pid"
    if [[ ${#pids[@]} -gt 0 && "$quiet" != "quiet" ]]; then info "Stopped ${#pids[@]} host-native Glimmer process(es)"; fi
    return 0
}

prepare_run() {
    local kf
    kf="$(key_file)"
    if ! is_loopback "$HOST" && [[ -z "$kf" ]]; then
        die "Binding $HOST needs an API key. Set GLIMMER_API_KEY_FILE, or LLAMA_API_KEY in docker/.env. Default bind is 127.0.0.1."
    fi
    KEY_PATH="$kf"
}

profile_env_prefix() {
    local id env_json k v
    id="$(profile_id)"
    env_json="$(jq -c --arg id "$id" '.profiles[] | select(.id==$id) | .env // {}' "$PROFILES")"
    while IFS=$'\t' read -r k v; do
        [[ -n "$k" ]] && printf '%s=%s ' "$k" "$v"
    done < <(jq -r 'to_entries[] | [.key, .value] | @tsv' <<<"$env_json")
}

export_profile_env() {
    local id env_json k v
    id="$(profile_id)"
    env_json="$(jq -c --arg id "$id" '.profiles[] | select(.id==$id) | .env // {}' "$PROFILES")"
    while IFS=$'\t' read -r k v; do
        [[ -n "$k" ]] && export "$k=$v"
    done < <(jq -r 'to_entries[] | [.key, .value] | @tsv' <<<"$env_json")
}

cmd_print_cmd() {
    prepare_run
    GLIMMER_PRINT_ONLY=1
    local -a argv=()
    while IFS= read -r a; do argv+=("$a"); done < <(build_args "$KEY_PATH")
    profile_env_prefix
    printf '%s' "$BIN"
    printf ' %q' "${argv[@]}"
    printf '\n'
}

start_one() {
    local pidfile="$1" logfile="$2" gpu_index="$3" port="$4"
    local -a argv=()
    while IFS= read -r a; do argv+=("$a"); done < <(build_args "$KEY_PATH" "$gpu_index" "$port")
    export_profile_env
    mkdir -p "$(dirname "$logfile")"
    if [[ -n "$gpu_index" ]]; then
        CUDA_VISIBLE_DEVICES="$gpu_index" setsid nohup "$BIN" "${argv[@]}" >"$logfile" 2>&1 < /dev/null &
    else
        setsid nohup "$BIN" "${argv[@]}" >"$logfile" 2>&1 < /dev/null &
    fi
    echo $! > "$pidfile"
}

replica_count() {
    local replicas
    replicas="$(profile '.replicas')"
    if [[ "$replicas" == "2" ]]; then
        printf '2'
    else
        printf '1'
    fi
}

replica_port() {
    local index="$1"
    if [[ "$index" == "1" ]]; then
        printf '%s' "$((PORT + 10))"
    else
        printf '%s' "$PORT"
    fi
}

health_ok() {
    local port="$1"
    curl -sf -m 3 "http://127.0.0.1:${port}/health" 2>/dev/null | grep -q '"ok"'
}

wait_replicas_healthy() {
    local i port2
    port2="$(replica_port 1)"
    for i in $(seq 1 150); do
        if health_ok "$PORT"; then
            if [[ "$(replica_count)" != "2" ]] || health_ok "$port2"; then
                info "Ready"
                return 0
            fi
        fi
        kill -0 "$(cat "$PIDFILE")" 2>/dev/null || { tail -n 20 "$LOG" >&2; die "llama-server exited. See $LOG"; }
        if [[ "$(replica_count)" == "2" ]]; then
            if [[ -f "$PIDFILE2" ]] && ! kill -0 "$(cat "$PIDFILE2")" 2>/dev/null; then
                tail -n 20 "$STATE_DIR/logs/glimmer-gpu1.log" >&2
                die "GPU 1 llama-server exited. See $STATE_DIR/logs/glimmer-gpu1.log"
            fi
        fi
        sleep 2
    done
    die "llama-server did not become healthy in 5 minutes. See $LOG"
}

cmd_serve() {
    local foreground=0
    [[ "${1:-}" == "--foreground" ]] && foreground=1
    prepare_run
    if muse_inference_running; then
        die "Do not start llama.cpp Vulkan while muse-inference is running on the same iGPU. Stop muse-inference first."
    fi
    [[ -x "$BIN" ]] || die "No llama-server at $BIN. Run: bash scripts/glimmer.sh build"
    [[ -f "$(model_path)" ]] || die "No model at $(model_path). Run: bash scripts/glimmer.sh fetch"
    [[ -f "$(drafter_path)" ]] || die "No drafter at $(drafter_path). Run: bash scripts/glimmer.sh fetch"
    if [[ "$foreground" == "1" ]]; then
        local -a argv=()
        while IFS= read -r a; do argv+=("$a"); done < <(build_args "$KEY_PATH")
        export_profile_env
        exec "$BIN" "${argv[@]}"
    fi
    if [[ -f "$PIDFILE" ]] && kill -0 "$(cat "$PIDFILE")" 2>/dev/null; then
        info "Already running (pid $(cat "$PIDFILE"))"
        return 0
    fi
    local replicas
    replicas="$(replica_count)"
    if [[ "$replicas" == "2" ]]; then
        start_one "$PIDFILE" "$LOG" 0 "$PORT"
        start_one "$PIDFILE2" "$STATE_DIR/logs/glimmer-gpu1.log" 1 "$((PORT + 10))"
        info "Started Volta replicas: GPU 0 on port ${PORT}, GPU 1 on port $((PORT + 10))"
    else
        start_one "$PIDFILE" "$LOG" "" "$PORT"
        info "Started llama-server (pid $(cat "$PIDFILE")) on ${HOST}:${PORT}. Log: $LOG"
    fi
    wait_replicas_healthy
}

cmd_stop() {
    local f
    for f in "$PIDFILE" "$PIDFILE2"; do
        if [[ -f "$f" ]] && kill -0 "$(cat "$f")" 2>/dev/null; then
            kill "$(cat "$f")"
        fi
        rm -f "$f"
    done
    info "Stopped"
}

cmd_status() {
    local port2
    port2="$(replica_port 1)"
    if [[ -f "$PIDFILE" ]] && kill -0 "$(cat "$PIDFILE")" 2>/dev/null; then
        info "GPU 0 running (pid $(cat "$PIDFILE")) on port ${PORT}, $(curl -s -m 3 "http://127.0.0.1:${PORT}/health" 2>/dev/null || echo 'no health answer')"
    else
        info "GPU 0 not running on port ${PORT}"
    fi
    if [[ "$(replica_count)" == "2" ]] || pid_is_live "$PIDFILE2"; then
        if pid_is_live "$PIDFILE2"; then
            info "GPU 1 running (pid $(cat "$PIDFILE2")) on port ${port2}, $(curl -s -m 3 "http://127.0.0.1:${port2}/health" 2>/dev/null || echo 'no health answer')"
        else
            info "GPU 1 not running on port ${port2}"
        fi
    fi
}

cmd_logs() {
    if [[ "$(glimmer_runtime)" == "docker" ]]; then
        cmd_docker_logs "$@"
        return
    fi
    # Follow like docker compose logs -f; `openmono logs -f` passes -f through.
    local lines=100 a
    for a in "$@"; do [[ "$a" =~ ^[0-9]+$ ]] && lines="$a"; done
    [[ -f "$LOG" ]] || { info "no log yet"; return 0; }
    tail -n "$lines" -f "$LOG"
}

cmd_prepare() {
    cmd_fetch
    if [[ "$(glimmer_runtime)" == "docker" ]]; then
        info "Linux serves Glimmer from the Docker image $(docker_image); no host build"
        return 0
    fi
    cmd_build
}

cmd_rocm_recipe() {
    cmd_rocm_guard
    cat <<'EOF'
ROCm muse-inference fallback for a Ryzen 9 7940HS brick with 32 GB RAM.
This is a working second engine, not the default. Stop llama.cpp Vulkan first.

python3 -m venv venv && ./venv/bin/pip install --no-deps \
  --index-url https://stable.repo.amd.com/rocm/whl-next/ \
  rocm-sdk-core==10.0.0 rocm-sdk-libraries==10.0.0 rocm-sdk-device-gfx1103==10.0.0
./venv/bin/pip install ./muse_inference-0.1.0rc7+rocm10.0-py3-none-manylinux_2_34_x86_64.whl
# wheel: https://github.com/meta-models/muse-inference/releases/tag/v0.1.0rc7
# kernel: add amdgpu.cwsr_enable=0 to GRUB_CMDLINE_LINUX_DEFAULT, update-grub, reboot
# confirm: cat /sys/module/amdgpu/parameters/cwsr_enable prints 0
./venv/bin/muse-inference serve --native-device gpu
# catalog variant native-int4, DFlash-2 draft 7
EOF
}

cmd_write_settings() {
    local settings; settings="$(glimmer_settings_file)"
    mkdir -p "$(dirname "$settings")"
    [[ -f "$settings" ]] || echo '{}' > "$settings"
    local effort temp top_p top_k min_p ctx slots max_out
    effort="$(profile '.client.reasoning_effort')"
    if [[ -n "${OPENMONO_REASONING_EFFORT:-}" ]]; then
        effort="$OPENMONO_REASONING_EFFORT"
    fi
    temp="$(profile '.client.temperature')"
    top_p="$(profile '.client.top_p')"
    top_k="$(profile '.client.top_k')"
    min_p="$(profile '.client.min_p')"
    ctx="$(profile '.client.context_size')"
    slots="$(profile '.client.parallel_slots')"
    max_out="$(profile '.client.max_output_tokens')"
    local tmp
    tmp="$(mktemp "${settings}.tmp.XXXXXX")"
    jq --arg model "Muse Glimmer 1.5 30B" --arg effort "$effort" \
        --argjson temp "$temp" --argjson top_p "$top_p" --argjson top_k "$top_k" \
        --argjson min_p "$min_p" --argjson ctx "$ctx" --argjson slots "$slots" \
        --argjson max_out "$max_out" '
        .llm = (.llm // {})
        | .llm.model = $model
        | .llm.reasoning_effort = $effort
        | .llm.temperature = $temp
        | .llm.top_p = $top_p
        | .llm.top_k = $top_k
        | .llm.min_p = $min_p
        | .llm.max_output_tokens = $max_out
        | .inference = (.inference // {})
        | .inference.ctx_size = $ctx
        | .inference.parallel_slots = $slots
        ' "$settings" > "$tmp"
    mv "$tmp" "$settings"
}

# --no-vision may appear anywhere on the command line.
_glimmer_args=()
for _a in "$@"; do
    if [[ "$_a" == "--no-vision" ]]; then GLIMMER_NO_VISION=1; else _glimmer_args+=("$_a"); fi
done
set -- ${_glimmer_args[@]+"${_glimmer_args[@]}"}

case "${1:-help}" in
    decide)     shift; bash "$TIER_SH" decide "$@" ;;
    detect)     shift; bash "$TIER_SH" detect "$@" ;;
    fetch)      cmd_fetch ;;
    build)      cmd_build ;;
    prepare)    cmd_prepare ;;
    print-cmd)  cmd_print_cmd ;;
    runtime)    glimmer_runtime; printf '\n' ;;
    print-override) GLIMMER_PRINT_ONLY=1; cmd_print_override ;;
    write-override) shift; cmd_write_override "$@" ;;
    print-cmake) cmd_print_cmake ;;
    print-cudaflags) shift; cuda_flags_with_amx_guard "${1:-0}"; printf "\n" ;;
    serve|start) shift
                if [[ "$(glimmer_runtime)" == "docker" ]]; then cmd_docker_serve "$@"; else cmd_serve "$@"; fi ;;
    stop)       if [[ "$(glimmer_runtime)" == "docker" ]]; then cmd_docker_stop; else cmd_stop; fi ;;
    stop-host)  stop_host_native ;;
    status)     if [[ "$(glimmer_runtime)" == "docker" ]]; then cmd_docker_status; else cmd_status; fi ;;
    logs)       cmd_logs "$@" ;;
    rocm-guard) cmd_rocm_guard ;;
    rocm-recipe) cmd_rocm_recipe ;;
    muse-guard) cmd_muse_inference_guard ;;
    write-settings) cmd_write_settings ;;
    help|--help|-h|*) sed -n '2,14p' "$0" | sed 's/^# \?//' ;;
esac
