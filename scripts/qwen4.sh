#!/usr/bin/env bash
# OpenMonoAgent.ai — Qwen4-35B-A3B profiles for Strata v0.2.29 (Control and engine 0.1.77).
#
# The profile table is scripts/qwen4-profiles.json. This script detects the
# machine, selects a row, and writes the server config plus the OMA client
# settings. Selection itself is scripts/qwen4_select.py so the table stays
# the only place a new tier is added.
#
#   qwen4.sh probe                 hardware JSON (or mocked env)
#   qwen4.sh decide                decision JSON
#   qwen4.sh detect                shell assignments for install.sh
#   qwen4.sh render                write qwen4-server.json and settings
#   qwen4.sh prepare               render, weights, and the Strata package
#   qwen4.sh fetch-weights         download the GGUF shards for the decision (sha256 checked)
#   qwen4.sh mtp-drafter           q4_0 MTP drafter for the 12 GB row (q8_0 rows: Strata 0.2.29 builds it, no-op)
#   qwen4.sh serve|stop|status|logs
#   qwen4.sh self-test             mocked hardware cases
#
# Mocked probe (self-test and CI):
#   QWEN4_MOCK=1
#   QWEN4_MOCK_GPUS=$'Name,24576\nName,24576'    empty means no GPU
#   QWEN4_MOCK_CUDA=13.0                         empty means unknown
#   QWEN4_MOCK_RAM_GIB=62
#   QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c"
#   QWEN4_MOCK_DISK_ROTATIONAL=0                 1 = HDD
#   QWEN4_MOCK_DISK_MBPS=1800                    empty means not measured
#   QWEN4_MOCK_AMD_IGPU=1                        Ryzen 9 7940HS + Radeon 780M
#   OPENMONO_QWEN4_PROFILE=24gb-ram64            optional override
#
# Strata rejects --parallel together with --batch. Every Qwen4
# profile is one slot, and serve never passes --parallel.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(dirname "$SCRIPT_DIR")"
SELECT_PY="$SCRIPT_DIR/qwen4_select.py"
PROFILES="$SCRIPT_DIR/qwen4-profiles.json"
# One models directory for install, prepare and serve. install.sh downloads to
# <repo>/models, so that is the default here too. The first explicit setting
# wins: OPENMONO_MODELS_DIR, QWEN4_MODELS_DIR, QWEN4_MODEL_DIR, then the path
# the last prepare recorded in qwen4-strata.env, then <repo>/models.
refresh_paths() {
    STATE_DIR="${OPENMONO_STATE_DIR:-$HOME/.openmono}"
    SETTINGS="${OPENMONO_SETTINGS_FILE:-$STATE_DIR/settings.json}"
    STRATA_STATE="$STATE_DIR/qwen4-strata.env"
    local saved_models="" saved_config=""
    if [[ -f "$STRATA_STATE" ]]; then
        saved_models="$(sed -n 's/^QWEN4_MODEL_DIR=//p' "$STRATA_STATE" | head -1)"
        saved_config="$(sed -n 's/^QWEN4_STRATA_CONFIG=//p' "$STRATA_STATE" | head -1)"
    fi
    if [[ -n "${OPENMONO_MODELS_DIR:-}" ]]; then
        MODEL_DIR="$OPENMONO_MODELS_DIR"
    elif [[ -n "${QWEN4_MODELS_DIR:-}" ]]; then
        MODEL_DIR="$QWEN4_MODELS_DIR"
    elif [[ -n "${QWEN4_MODEL_DIR:-}" ]]; then
        MODEL_DIR="$QWEN4_MODEL_DIR"
    elif [[ -n "$saved_models" ]]; then
        MODEL_DIR="$saved_models"
    else
        MODEL_DIR="$REPO_DIR/models"
    fi
    STRATA_SRC="${QWEN4_STRATA_SRC:-${QWEN4_SRC_DIR:-$STATE_DIR/strata-src}}"
    STRATA_DATA="${QWEN4_STRATA_DATA:-$STATE_DIR/strata-data}"
    STRATA_CONFIG="${QWEN4_STRATA_CONFIG:-$saved_config}"
}
refresh_paths

info() { printf '[qwen4] %s\n' "$*"; }
warn() { printf '[qwen4] %s\n' "$*" >&2; }
die()  { printf '[qwen4] %s\n' "$*" >&2; exit 1; }

need_jq() { command -v jq >/dev/null 2>&1 || die "jq is required"; }
need_py() { command -v python3 >/dev/null 2>&1 || die "python3 is required"; }

trim() {
    local s="$1"
    s="${s#"${s%%[![:space:]]*}"}"
    s="${s%"${s##*[![:space:]]}"}"
    printf '%s' "$s"
}

probe_gpus_from_lines() {
    # Lines are "name,vram_mib" or "name,vram_mib,compute_cap" (nvidia-smi CSV).
    local line name mem cap rest gpus='[]'
    while IFS= read -r line; do
        line="$(trim "$line")"
        [[ -z "$line" ]] && continue
        name="$(trim "${line%%,*}")"
        rest="${line#*,}"
        if [[ "$rest" == *","* ]]; then
            mem="$(trim "${rest%%,*}")"
            cap="$(trim "${rest#*,}")"
        else
            mem="$(trim "$rest")"
            cap=""
        fi
        [[ "$mem" =~ ^[0-9]+$ ]] || mem=0
        if [[ -n "$cap" ]]; then
            gpus="$(jq -n --argjson g "$gpus" --arg n "$name" --argjson m "$mem" --arg c "$cap" \
                '$g + [{name:$n, vram_mib:$m, compute_cap:$c}]')"
        else
            gpus="$(jq -n --argjson g "$gpus" --arg n "$name" --argjson m "$mem" \
                '$g + [{name:$n, vram_mib:$m}]')"
        fi
    done
    printf '%s' "$gpus"
}

block_base() {
    # sda1 -> sda, nvme0n1p2 -> nvme0n1. Leave nvme0n1 and dm-0 alone.
    local base="$1"
    if [[ "$base" =~ ^nvme[0-9]+n[0-9]+p[0-9]+$ ]]; then
        printf '%s' "${base%%p[0-9]*}"
        return
    fi
    if [[ "$base" =~ ^[a-z]+[0-9]+$ ]]; then
        printf '%s' "${base%%[0-9]*}"
        return
    fi
    printf '%s' "$base"
}

probe_disk() {
    # Prints "rotational mbps" (mbps is empty when not measured).
    local path="${QWEN4_DISK_PATH:-$HOME}" rota="" mbps="" dev base sys
    [[ -d "$path" ]] || path="/"
    dev="$(df -P "$path" 2>/dev/null | awk 'NR==2 {print $1}')"
    if [[ -n "$dev" ]]; then
        base="$(block_base "$(basename "$dev")")"
        for sys in "/sys/block/$base/queue/rotational" "/sys/class/block/$base/queue/rotational"; do
            if [[ -f "$sys" ]]; then
                rota="$(tr -dc '0-9' < "$sys" || true)"
                break
            fi
        done
    fi
    if [[ "$rota" == "1" ]]; then
        printf '%s %s\n' "1" ""
        return
    fi
    # One short synced write. Failure leaves the speed unset (not "slow").
    local tmp bytes start end ns
    tmp="$(mktemp "${TMPDIR:-/tmp}/qwen4-disk.XXXXXX")" || true
    if [[ -n "$tmp" ]]; then
        start="$(date +%s%N 2>/dev/null || echo 0)"
        if dd if=/dev/zero of="$tmp" bs=1M count=16 conv=fdatasync status=none 2>/dev/null; then
            end="$(date +%s%N 2>/dev/null || echo 0)"
            bytes=$((16 * 1024 * 1024))
            ns=$((end - start))
            if [[ "$ns" -gt 0 ]]; then
                mbps="$(awk -v b="$bytes" -v ns="$ns" 'BEGIN { printf "%.0f", (b/1048576) / (ns/1e9) }')"
            fi
        fi
        rm -f "$tmp"
    fi
    printf '%s %s\n' "${rota:-}" "$mbps"
}

cmd_probe() {
    need_jq
    local gpus cuda ram flags rota mbps amd=false vk=false
    # AMD_IGPU_MODE=1: the person picked the iGPU (Vulkan) stack at setup (install_prereqs.sh).
    [[ "${AMD_IGPU_MODE:-0}" == "1" ]] && vk=true
    if [[ "${QWEN4_MOCK:-0}" == "1" ]]; then
        [[ "${QWEN4_MOCK_AMD_IGPU:-0}" == "1" ]] && amd=true
        gpus="$(printf '%s\n' "${QWEN4_MOCK_GPUS:-}" | probe_gpus_from_lines)"
        cuda="${QWEN4_MOCK_CUDA:-}"
        ram="${QWEN4_MOCK_RAM_GIB:-0}"
        flags="${QWEN4_MOCK_CPUFLAGS:-}"
        rota="${QWEN4_MOCK_DISK_ROTATIONAL:-}"
        mbps="${QWEN4_MOCK_DISK_MBPS:-}"
    else
        local query=""
        if command -v nvidia-smi >/dev/null 2>&1; then
            query="$(nvidia-smi --query-gpu=name,memory.total,compute_cap --format=csv,noheader,nounits 2>/dev/null || true)"
            cuda="$(nvidia-smi 2>/dev/null | sed -n 's/.*CUDA Version: *\([0-9.][0-9.]*\).*/\1/p' | head -1 || true)"
        else
            cuda=""
        fi
        gpus="$(printf '%s\n' "$query" | probe_gpus_from_lines)"
        ram=0
        if [[ -r /proc/meminfo ]]; then
            local kib
            kib="$(awk '/^MemTotal:/{print $2; exit}' /proc/meminfo)"
            [[ "$kib" =~ ^[0-9]+$ ]] && ram=$((kib / 1024 / 1024))
        fi
        flags=""
        if [[ -r /proc/cpuinfo ]]; then
            flags="$(awk -F: '/^flags/{gsub(/^[ \t]+/, "", $2); print $2; exit}' /proc/cpuinfo)"
        fi
        read -r rota mbps < <(probe_disk)
        # Ryzen 9 7940HS with the Radeon 780M iGPU (the same test install_prereqs.sh uses).
        if grep -m1 '^model name' /proc/cpuinfo 2>/dev/null | grep -qi '7940HS' \
            && { lspci 2>/dev/null | grep -qi 'radeon\|amdgpu' || lsmod 2>/dev/null | grep -q '^amdgpu '; }; then
            amd=true
        fi
    fi
    [[ "$ram" =~ ^[0-9]+$ ]] || ram=0
    local flag_json rota_json mbps_json cuda_json
    flag_json="$(printf '%s' "$flags" | jq -R 'split(" ") | map(select(length>0))')"
    if [[ "$rota" == "1" ]]; then rota_json=true
    elif [[ "$rota" == "0" ]]; then rota_json=false
    else rota_json=null
    fi
    if [[ "$mbps" =~ ^[0-9]+$ ]]; then mbps_json="$mbps"
    else mbps_json=null
    fi
    if [[ -n "$cuda" ]]; then cuda_json="$(jq -n --arg c "$cuda" '$c')"
    else cuda_json=null
    fi
    jq -n \
        --argjson gpus "$gpus" \
        --argjson cuda "$cuda_json" \
        --argjson ram "$ram" \
        --argjson flags "$flag_json" \
        --argjson rota "$rota_json" \
        --argjson mbps "$mbps_json" \
        --argjson amd "$amd" \
        --argjson vk "$vk" \
        '{gpus:$gpus, cuda:$cuda, ram_gib:$ram, cpu_flags:$flags, disk_rotational:$rota, disk_mbps:$mbps, amd_igpu:$amd, amd_igpu_mode:$vk}'
}

run_decide() {
    need_py
    local hw override="${OPENMONO_QWEN4_PROFILE:-${QWEN4_PROFILE_OVERRIDE:-}}"
    hw="$(cmd_probe)"
    printf '%s' "$hw" | python3 "$SELECT_PY" --profiles "$PROFILES" --override "$override" "$@"
}

cmd_decide() { run_decide; }
cmd_detect() { run_decide --shell; }

write_settings() {
    local decision="$1"
    local use
    use="$(jq -r '.use_qwen4' <<<"$decision")"
    [[ "$use" == "true" ]] || return 0
    need_jq
    mkdir -p "$(dirname "$SETTINGS")"
    [[ -f "$SETTINGS" ]] || echo '{}' > "$SETTINGS"
    local tmp
    tmp="$(mktemp "${SETTINGS}.tmp.XXXXXX")"
    jq --argjson d "$decision" '
        .llm = (.llm // {})
        | .llm.model = $d.model_name
        | .llm.max_output_tokens = $d.client.max_output_tokens
        | .llm.temperature = $d.client.temperature
        | .llm.top_p = $d.client.top_p
        | .llm.top_k = $d.client.top_k
        | .llm.presence_penalty = $d.client.presence_penalty
        | .llm.max_concurrent_requests = $d.client.max_concurrent_requests
        | if (.llm.endpoint // "") == "" then .llm.endpoint = "http://127.0.0.1:7474" else . end
        | del(.llm.reasoning_effort)
        | .llm.context_size = ($d.client.context_size // $d.server.context // .llm.context_size)
        | .inference = (.inference // {})
        | .inference.parallel_slots = ($d.parallel_slots // 1)
        | .inference.ctx_size = ($d.server.context // .inference.ctx_size)
        | .inference.qwen4_profile = $d.profile_id
        | .model_presets = (.model_presets // {})
        | .model_presets.qwen4 = {
            temperature: $d.client.temperature,
            top_p: $d.client.top_p,
            top_k: $d.client.top_k,
            presence_penalty: $d.client.presence_penalty,
            max_output_tokens: $d.client.max_output_tokens,
            max_concurrent_requests: $d.client.max_concurrent_requests,
            active: false
          }
    ' "$SETTINGS" > "$tmp"
    mv "$tmp" "$SETTINGS"
    chmod 0600 "$SETTINGS" 2>/dev/null || true
}

cmd_render() {
    need_jq
    refresh_paths
    local decision
    decision="$(cmd_decide)"
    mkdir -p "$STATE_DIR"
    printf '%s\n' "$decision" > "$STATE_DIR/qwen4-server.json"
    chmod 0600 "$STATE_DIR/qwen4-server.json" 2>/dev/null || true
    python3 -c '
import json, sys
sys.path.insert(0, "'"$SCRIPT_DIR"'")
from qwen4_select import shell_assignments
decision = json.load(open(sys.argv[1]))
open(sys.argv[2], "w").write(shell_assignments(decision))
' "$STATE_DIR/qwen4-server.json" "$STATE_DIR/qwen4.env"
    chmod 0600 "$STATE_DIR/qwen4.env" 2>/dev/null || true
    if [[ "$(jq -r '.use_qwen4' <<<"$decision")" == "true" && "$(jq -r '.backend' <<<"$decision")" == "strata" ]]; then
        local strata_env="$STATE_DIR/strata.env"
        if [[ -f "$strata_env" ]] && ! grep -q '^STRATA_FLAVOR="qwen4-0.2.26"$' "$strata_env"; then
            cp -a "$strata_env" "$strata_env.bak-before-qwen4"
        fi
        cat > "$strata_env" <<EOF
STRATA_FLAVOR="qwen4-0.2.26"
STRATA_VERSION="$(jq -r '.strata_version' <<<"$decision")"
STRATA_ENGINE="$(jq -r '.engine' <<<"$decision")"
STRATA_ENGINE_VERSION="$(jq -r '.engine_version' <<<"$decision")"
INFERENCE_PORT="${INFERENCE_PORT:-7474}"
INFERENCE_PARALLEL="1"
STRATA_MODEL="$(jq -r '.model_name' <<<"$decision")"
STRATA_QUANT="$(jq -r '.quant' <<<"$decision")"
STRATA_CONTEXT="$(jq -r '.server.context' <<<"$decision")"
STRATA_PACKAGE="$(jq -r '.package // empty' <<<"$decision")"
QWEN4_PROFILE="$(jq -r '.profile_id' <<<"$decision")"
EOF
        chmod 0600 "$strata_env" 2>/dev/null || true
    fi
    write_settings "$decision"
    jq -r '.reason' <<<"$decision"
}

# True when the file's sha256 is the expected one. No expected value, or
# QWEN4_SKIP_SHA=1, accepts the file. Unsloth re-uploaded these files with the
# same sizes (the Dec 7 MTP update), so the size alone cannot tell a stale copy.
sha_ok() {
    local file="$1" want="${2:-}" got
    [[ -z "$want" || "${QWEN4_SKIP_SHA:-0}" == "1" ]] && return 0
    got="$(sha256sum "$file" | awk '{print $1}')"
    [[ "$got" == "$want" ]]
}

fetch_one() {
    local url="$1" dest="$2" bytes="$3" sha="${4:-}"
    mkdir -p "$(dirname "$dest")"
    if [[ -f "$dest" ]]; then
        local got
        got="$(stat -c%s "$dest" 2>/dev/null || echo 0)"
        if [[ "$bytes" =~ ^[0-9]+$ && "$bytes" -gt 0 && "$got" == "$bytes" ]]; then
            if sha_ok "$dest" "$sha"; then
                info "Already present: $(basename "$dest")"
                return 0
            fi
            warn "$(basename "$dest") has the right size but another sha256 (an older upload). Downloading it again."
            rm -f "$dest"
        fi
    fi
    info "Downloading $(basename "$dest")"
    curl -fL --retry 3 --retry-delay 2 -C - -o "$dest.partial" "$url"
    if [[ "$bytes" =~ ^[0-9]+$ && "$bytes" -gt 0 ]]; then
        local got
        got="$(stat -c%s "$dest.partial" 2>/dev/null || echo 0)"
        [[ "$got" == "$bytes" ]] || die "Size mismatch for $(basename "$dest") (got $got, expected $bytes)"
    fi
    if ! sha_ok "$dest.partial" "$sha"; then
        rm -f "$dest.partial"
        die "Checksum mismatch for $(basename "$dest") (expected sha256 $sha)"
    fi
    mv "$dest.partial" "$dest"
}

cmd_fetch_weights() {
    refresh_paths
    [[ "${QWEN4_SKIP_DOWNLOAD:-0}" == "1" ]] && { info "Weight download skipped"; return 0; }
    need_jq
    local json="$STATE_DIR/qwen4-server.json"
    [[ -f "$json" ]] || die "No $json. Run: bash scripts/qwen4.sh render"
    local use
    use="$(jq -r '.use_qwen4' "$json")"
    [[ "$use" == "true" ]] || { info "Qwen4 weights not used for this machine"; return 0; }
    local count i url dest bytes sha
    count="$(jq -r '.model_shards | length' "$json")"
    for ((i = 0; i < count; i++)); do
        url="$(jq -r ".model_shards[$i].url" "$json")"
        dest="$MODEL_DIR/$(jq -r ".model_shards[$i].name" "$json")"
        bytes="$(jq -r ".model_shards[$i].bytes" "$json")"
        sha="$(jq -r ".model_shards[$i].sha256 // empty" "$json")"
        fetch_one "$url" "$dest" "$bytes" "$sha"
    done
    link_strata_shard2 "$json"
}

# Strata's setup looks for shard 2 under one name for every quant (it is the
# same PLE table in each). Hard link it so nothing is stored twice.
link_strata_shard2() {
    local json="$1" alias count i name
    alias="$(jq -r '.strata_setup.shard2_strata_name // empty' "$PROFILES")"
    [[ -n "$alias" ]] || return 0
    count="$(jq -r '.model_shards | length' "$json")"
    for ((i = 0; i < count; i++)); do
        name="$(jq -r ".model_shards[$i].name" "$json")"
        [[ "$name" == *"-00002-of-00002.gguf" ]] || continue
        [[ "$name" == "$alias" ]] && return 0
        [[ -f "$MODEL_DIR/$name" ]] || return 0
        if [[ ! -e "$MODEL_DIR/$alias" ]]; then
            ln "$MODEL_DIR/$name" "$MODEL_DIR/$alias" 2>/dev/null \
                || ln -s "$name" "$MODEL_DIR/$alias"
            info "Linked $alias -> $name (same bytes, Strata's name for shard 2)"
        fi
    done
}

cmd_prepare() {
    local reason
    reason="$(cmd_render)"
    info "$reason"
    cmd_disk_preflight
    local json="$STATE_DIR/qwen4-server.json"
    local use backend package
    use="$(jq -r '.use_qwen4' "$json")"
    [[ "$use" == "true" ]] || return 0
    backend="$(jq -r '.backend' "$json")"
    package="$(jq -r '.package // empty' "$json")"
    cmd_fetch_weights
    if [[ "$backend" != "strata" ]]; then
        info "Backend is $backend. llama.cpp is started by openmono, not by qwen4.sh serve."
        return 0
    fi
    cmd_strata_clone
    if [[ "$package" == "source" ]]; then
        cmd_build_source
    fi
    cmd_strata_setup
    cmd_mtp_drafter
    cmd_apply_config
}

# Non-interactive apt/dpkg inside Strata's setup and our CUDA install: no
# debconf questions and no needrestart prompt waiting on a terminal.
quiet_apt_env() {
    export DEBIAN_FRONTEND="${DEBIAN_FRONTEND:-noninteractive}"
    export NEEDRESTART_SUSPEND="${NEEDRESTART_SUSPEND:-1}"
    export NEEDRESTART_MODE="${NEEDRESTART_MODE:-l}"
}

cmd_strata_clone() {
    refresh_paths
    need_jq
    [[ "${QWEN4_MOCK:-0}" == "1" ]] && { info "mock: clone skipped"; return 0; }
    local tag repo commit
    tag="$(jq -r '.git_tag' "$PROFILES")"
    repo="$(jq -r '.repo' "$PROFILES")"
    commit="$(jq -r '.git_commit // empty' "$PROFILES")"
    if [[ -f "$STRATA_SRC/setup.sh" ]]; then
        info "Strata checkout present: $STRATA_SRC"
        if [[ -n "$commit" && "$(git -C "$STRATA_SRC" rev-parse HEAD 2>/dev/null || true)" != "$commit" ]]; then
            git -C "$STRATA_SRC" fetch --quiet --depth 1 origin "$commit" 2>/dev/null \
                && git -C "$STRATA_SRC" checkout --quiet "$commit" 2>/dev/null \
                && info "Strata checkout moved to $commit" \
                || warn "Could not move the Strata checkout to $commit. Leaving it as it is."
        fi
        return 0
    fi
    info "Cloning Strata $tag into $STRATA_SRC"
    git clone --depth 1 --branch "$tag" "$repo" "$STRATA_SRC"
    # v0.2.29's tag source is the 0.1.77 engine and Control the profiles use.
    # git_commit is that tag's commit, pinned so a moved tag cannot change the build.
    if [[ -n "$commit" ]]; then
        git -C "$STRATA_SRC" fetch --depth 1 origin "$commit" \
            && git -C "$STRATA_SRC" checkout --quiet "$commit" \
            || die "Could not fetch Strata commit $commit"
    fi
}

# Strata's own setup prepares the GGUF for the engine (trunk view, pack, expert
# profile, MTP runtime) and writes terminal/strata-<model>.json. The shards are
# already in MODEL_DIR, so --gguf-dir means nothing is downloaded twice.
cmd_strata_setup() {
    refresh_paths
    need_jq
    local json="$STATE_DIR/qwen4-server.json" port="${INFERENCE_PORT:-7474}"
    [[ -f "$json" ]] || die "No $json. Run: bash scripts/qwen4.sh render"
    local -a args=()
    while IFS= read -r a; do
        [[ -n "$a" ]] && args+=("$a")
    done < <(jq -r '.strata_setup_args[]' "$json")
    args+=(--gguf-dir "$MODEL_DIR" --data-dir "$STRATA_DATA" --port "$port" --yes --no-start --no-browser)
    if [[ "${QWEN4_MOCK:-0}" == "1" ]]; then
        printf 'setup.sh %s\n' "${args[*]}"
        return 0
    fi
    quiet_apt_env
    local major
    major="$(jq -r '.cuda_toolkit // empty' "$json")"
    [[ -n "$major" ]] && nvcc_on_path "$major" >/dev/null 2>&1 || true
    if [[ "$(jq -r '.package // empty' "$json")" == "source" ]]; then
        # Strata's setup checks the CPU again; this keeps its engine choice in step with ours.
        export STRATA_ISA_FLOOR="${STRATA_ISA_FLOOR:-avx}"
    fi
    mkdir -p "$STATE_DIR/logs"
    local log="$STATE_DIR/logs/strata-setup-qwen4.log"
    info "Strata setup: ./setup.sh ${args[*]}"
    info "Strata setup log: $log (the trunk view, pack and MTP runtime take 10 to 20 minutes)"
    if ! (cd "$STRATA_SRC" && ./setup.sh "${args[@]}" </dev/null >"$log" 2>&1); then
        tail -n 20 "$log" | sed 's/\x1b\[[0-9;]*[A-Za-z]//g' >&2 || true
        die "Strata setup failed. Log: $log"
    fi
    local cfg
    cfg="$(ls -t "$STRATA_SRC"/terminal/strata-*.json "$STRATA_SRC"/strata-*.json 2>/dev/null | head -1 || true)"
    [[ -n "$cfg" && -f "$cfg" ]] || die "Strata setup finished but wrote no strata-*.json in $STRATA_SRC/terminal"
    {
        echo "QWEN4_STRATA_CONFIG=$cfg"
        echo "QWEN4_MODEL_DIR=$MODEL_DIR"
        echo "QWEN4_STRATA_SRC=$STRATA_SRC"
    } > "$STRATA_STATE"
    chmod 0600 "$STRATA_STATE" 2>/dev/null || true
    STRATA_CONFIG="$cfg"
    info "Strata server config: $cfg"
}

# Strata 0.2.29's setup builds the Qwen4 draft layer itself at the pinned Dec 7
# Qwen revision (e45bb9529f2e) with q8_0 experts, every tensor checked against
# the pinned hashes, so for q8_0 this step does nothing. The one thing it still
# does is the q4_0-experts drafter a profile asks for (mtp_experts, the 12 GB
# row: 547 MiB instead of 931 MiB of VRAM), built in place in the folder the
# config's qwen4_mtp key names with Strata's own tools. A failure keeps the
# drafter setup made.
cmd_mtp_drafter() {
    refresh_paths
    need_jq
    local json="$STATE_DIR/qwen4-server.json"
    [[ -f "$json" ]] || die "No $json. Run: bash scripts/qwen4.sh render"
    [[ "$(jq -r '.backend' "$json")" == "strata" ]] || return 0
    local repo rev experts
    repo="$(jq -r '.mtp_drafter.repo // empty' "$json")"
    rev="$(jq -r '.mtp_drafter.revision // empty' "$json")"
    experts="$(jq -r '.mtp_drafter.experts // empty' "$json")"
    [[ -n "$rev" ]] || { info "No MTP drafter revision in the profile table"; return 0; }
    [[ "$experts" == "q8_0" || "$experts" == "q4_0" ]] || die "Unknown MTP drafter experts format '$experts' (q8_0 or q4_0)"
    if [[ "$experts" == "q8_0" ]]; then
        info "MTP drafter: Strata's setup already builds the draft layer at Qwen revision ${rev:0:12} with q8_0 experts. Nothing to rebuild."
        return 0
    fi
    local base="${HF_ENDPOINT:-https://huggingface.co}"
    local src="${base%/}/$repo/resolve/$rev/"
    local ctl="$STRATA_SRC/terminal" py="$STRATA_SRC/terminal/.venv/bin/python"
    [[ -x "$py" ]] || py="python3"
    if [[ "${QWEN4_MOCK:-0}" == "1" ]]; then
        printf 'mtp-drafter %s experts=%s via tools/mtp_fetch.py, mtp_pack.py --experts %s, mtp_rt.py\n' "$rev" "$experts" "$experts"
        return 0
    fi
    [[ -n "$STRATA_CONFIG" && -f "$STRATA_CONFIG" ]] || die "No Strata server config. Run: bash scripts/qwen4.sh prepare"
    local rt
    rt="$(jq -r '.qwen4_mtp // empty' "$STRATA_CONFIG")"
    if [[ -z "$rt" ]]; then
        warn "The Strata config has no qwen4_mtp drafter (MTP is off here). Skipping the drafter rebuild."
        return 0
    fi
    local want="$repo@$rev experts=$experts" marker="$rt/.openmono-drafter"
    if [[ -f "$rt/dense.bin" && -f "$marker" && "$(cat "$marker")" == "$want" ]]; then
        info "MTP drafter already at $rev ($experts)"
        return 0
    fi
    local tool
    for tool in mtp_fetch mtp_pack mtp_rt; do
        [[ -f "$ctl/tools/$tool.py" ]] || { warn "Strata has no tools/$tool.py. Keeping the drafter its setup made."; return 0; }
    done
    local work="${rt%/}.build" log="$STATE_DIR/logs/qwen4-drafter.log"
    mkdir -p "$STATE_DIR/logs"
    info "Building the MTP drafter at Qwen revision ${rev:0:12} with $experts experts (log: $log)"
    rm -rf "$work"
    mkdir -p "$work"
    if ! (
        cd "$ctl"
        export PYTHONPATH="$ctl"
        "$py" tools/mtp_fetch.py fetch --out "$work/bf16" --repo "$src"
        "$py" tools/mtp_pack.py --src "$work/bf16" --experts "$experts" --out "$work/mtp-$experts.gguf"
        "$py" tools/mtp_rt.py --gguf "$work/mtp-$experts.gguf" --out "$work/rt"
        [[ -f "$ctl/data/draft_vocab.bin" ]] && cp "$ctl/data/draft_vocab.bin" "$work/rt/draft_vocab.bin"
        [[ -f "$work/rt/dense.bin" ]]
    ) >"$log" 2>&1; then
        tail -n 12 "$log" | sed 's/\x1b\[[0-9;]*[A-Za-z]//g' >&2 || true
        rm -rf "$work"
        warn "The MTP drafter rebuild failed. Keeping the drafter Strata's setup made."
        return 0
    fi
    printf '%s\n' "$want" > "$work/rt/.openmono-drafter"
    rm -rf "${rt%/}.old"
    mv "$rt" "${rt%/}.old"
    mv "$work/rt" "$rt"
    rm -rf "${rt%/}.old" "$work"
    info "MTP drafter ready: $rt ($experts experts, Qwen revision ${rev:0:12})"
}

shared_api_key() {
    if [[ -n "${STRATA_API_KEY:-}" ]]; then printf '%s' "$STRATA_API_KEY"; return 0; fi
    local env_file="$REPO_DIR/docker/.env"
    [[ -f "$env_file" ]] && sed -n 's/^LLAMA_API_KEY=//p' "$env_file" | head -1 || true
}

local_engine() {
    find "$STRATA_SRC/build" -maxdepth 2 -type f -executable -name strata 2>/dev/null | head -1 || true
}

# Loopback unless the operator opts in with STRATA_HOST (for example 0.0.0.0).
# A non-loopback bind still requires the shared API key; cmd_serve refuses to
# start without one. The agent container reaches loopback through the docker
# bridge relay (scripts/strata.sh bridge-start), the same path as Flash-Next.
bind_host() {
    printf '%s' "${STRATA_HOST:-127.0.0.1}"
}

bind_is_loopback() {
    case "${1:-}" in 127.*|localhost|::1) return 0 ;; *) return 1 ;; esac
}

# Profile settings, the locally built engine (source rows), the bind address
# and the shared key go into Strata's config. The key never reaches argv.
cmd_apply_config() {
    refresh_paths
    need_jq
    local json="$STATE_DIR/qwen4-server.json" exe=""
    [[ -n "$STRATA_CONFIG" && -f "$STRATA_CONFIG" ]] || die "No Strata server config. Run: bash scripts/qwen4.sh prepare"
    if [[ "$(jq -r '.package // empty' "$json")" == "source" ]]; then
        exe="$(local_engine)"
        [[ -n "$exe" ]] || die "The source build of the engine is missing in $STRATA_SRC/build. Run: bash scripts/qwen4.sh prepare"
    fi
    QWEN4_SHARED_KEY="$(shared_api_key)" python3 "$SELECT_PY" apply-config \
        --config "$STRATA_CONFIG" --decision "$json" --exe "$exe" \
        --host "$(bind_host)" --key-env QWEN4_SHARED_KEY | sed 's/^/[qwen4] /'
}

cmd_fetch_package() {
    [[ "${QWEN4_SKIP_DOWNLOAD:-0}" == "1" ]] && { info "Package download skipped"; return 0; }
    need_jq
    local json="$STATE_DIR/qwen4-server.json"
    local file sha feed dest
    file="$(jq -r '.package_file // empty' "$json")"
    [[ -n "$file" ]] || die "No CUDA package selected"
    local pkg
    pkg="$(jq -r '.package' "$json")"
    sha="$(jq -r --arg p "$pkg" '.cuda_packages[$p].sha256 // empty' "$PROFILES")"
    feed="$(jq -r '.feed' "$PROFILES")"
    dest="$STATE_DIR/pkg/$file"
    mkdir -p "$STATE_DIR/pkg"
    if [[ ! -f "$dest" ]]; then
        info "Downloading Strata package $file"
        curl -fL --retry 3 --retry-delay 2 -o "$dest.partial" "$feed/$file"
        if [[ -n "$sha" ]]; then
            printf '%s  %s\n' "$sha" "$dest.partial" | sha256sum -c --status - \
                || die "Checksum mismatch for $file"
        fi
        mv "$dest.partial" "$dest"
    fi
    local extract="$STATE_DIR/strata-q4-lite"
    mkdir -p "$extract"
    tar -xzf "$dest" -C "$extract"
    info "Strata package extracted to $extract"
}

nvcc_version() {
    if [[ "${QWEN4_MOCK:-0}" == "1" ]]; then
        printf '%s' "${QWEN4_MOCK_NVCC_VERSION:-}"
        return 0
    fi
    local nvcc=""
    if command -v nvcc >/dev/null 2>&1; then
        nvcc="$(command -v nvcc)"
    else
        local candidate
        for candidate in /usr/local/cuda/bin/nvcc /usr/local/cuda-13*/bin/nvcc /usr/local/cuda-12*/bin/nvcc; do
            [[ -x "$candidate" ]] && nvcc="$candidate" && break
        done
    fi
    [[ -n "$nvcc" ]] || return 0
    "$nvcc" --version 2>/dev/null | sed -n 's/.*release \([0-9][0-9]*\.[0-9][0-9]*\).*/\1/p' | head -1
}

nvcc_on_path() {
    local major="$1" bin=""
    if [[ "${QWEN4_MOCK:-0}" == "1" ]]; then
        return 0
    fi
    local candidate
    for candidate in "/usr/local/cuda-${major}/bin" /usr/local/cuda-"${major}".*/bin /usr/local/cuda/bin; do
        [[ -x "$candidate/nvcc" ]] || continue
        bin="$candidate"
        break
    done
    if [[ -n "$bin" ]]; then
        export PATH="$bin:$PATH"
        hash -r || true
    fi
    command -v nvcc >/dev/null 2>&1
}

# A Qwen4 source build needs nvcc for the toolkit major the driver can compile
# (13 on a CUDA 13 driver, 12 when the card or driver stays on cuda12). Prereqs
# only installs that toolkit for an explicit Flash-Next or Strata request, so
# an auto-picked no-AVX2 profile must do it here, before cmake.
cmd_ensure_cuda() {
    need_jq
    local decision major have
    decision="$(cmd_decide)"
    if [[ "$(jq -r '.package' <<<"$decision")" != "source" ]]; then
        info "Qwen4 package is not a source build. CUDA toolkit install is not required."
        return 0
    fi
    major="$(jq -r '.cuda_toolkit // empty' <<<"$decision")"
    if [[ -z "$major" ]]; then
        die "Qwen4 source build needs a CUDA 12 or 13 toolkit, but the driver CUDA version is too old or unknown. Install the toolkit, put nvcc on PATH, and retry."
    fi
    have="$(nvcc_version)"
    if [[ "$have" == "$major."* || "$have" == "$major" ]]; then
        info "nvcc ${have} matches CUDA toolkit ${major}."
        nvcc_on_path "$major"
        printf 'cuda-ok-%s\n' "$major"
        return 0
    fi
    info "CUDA toolkit ${major} is required for this Qwen4 source build (nvcc ${have:-not found}). Installing it before cmake."
    if [[ "${QWEN4_MOCK:-0}" == "1" ]]; then
        if [[ "${QWEN4_MOCK_CUDA_INSTALL_FAIL:-0}" == "1" ]]; then
            die "CUDA toolkit ${major} could not be installed. nvcc is not on PATH. Install cuda-toolkit-${major} and retry."
        fi
        printf 'install-cuda-%s\n' "$major"
        return 0
    fi
    if [[ "$major" == "13" ]]; then
        bash "$SCRIPT_DIR/strata.sh" update-cuda \
            || die "CUDA 13 toolkit install failed. nvcc must be on PATH before the Qwen4 source build. Retry: bash scripts/strata.sh update-cuda"
    else
        die "CUDA toolkit ${major} is not installed and automatic install covers CUDA 13 only (bash scripts/strata.sh update-cuda). Install cuda-toolkit-${major}, put nvcc on PATH, and retry."
    fi
    nvcc_on_path "$major"
    have="$(nvcc_version)"
    if [[ "$have" != "$major."* && "$have" != "$major" ]]; then
        die "CUDA toolkit ${major} install finished but nvcc reports '${have:-not found}'. Add /usr/local/cuda/bin to PATH and retry."
    fi
    info "nvcc ${have} is on PATH."
    printf 'install-cuda-%s\n' "$major"
}

models_bytes_needed() {
    local decision="$1" total=0 i count name bytes dest
    if [[ "${QWEN4_MOCK_MODELS_PRESENT:-0}" == "1" ]]; then
        printf '0'
        return 0
    fi
    count="$(jq -r '.model_shards | length' <<<"$decision")"
    [[ "$count" =~ ^[0-9]+$ ]] || count=0
    for ((i = 0; i < count; i++)); do
        name="$(jq -r ".model_shards[$i].name" <<<"$decision")"
        bytes="$(jq -r ".model_shards[$i].bytes" <<<"$decision")"
        dest="${MODEL_DIR}/${name}"
        if [[ -f "$dest" && "$bytes" =~ ^[0-9]+$ ]]; then
            local got
            got="$(stat -c%s "$dest" 2>/dev/null || echo 0)"
            [[ "$got" == "$bytes" ]] && continue
        fi
        [[ "$bytes" =~ ^[0-9]+$ ]] || bytes=0
        total=$((total + bytes))
    done
    printf '%s' "$total"
}

free_bytes() {
    local path="$1"
    if [[ "${QWEN4_MOCK:-0}" == "1" ]]; then
        printf '%s' "${QWEN4_MOCK_FREE_BYTES:-99999999999999}"
        return 0
    fi
    mkdir -p "$path" 2>/dev/null || true
    df -B1 -P "$path" 2>/dev/null | awk 'NR==2 {print $4}'
}

# Abort before downloads when the filesystem cannot hold the toolkit, the
# Strata source build, the OpenMonoAgent and Caddy images, and the GGUF.
cmd_disk_preflight() {
    need_jq
    refresh_paths
    local decision needed=0 cuda=0 strata=0 oma=0 caddy=0 models=0 free path
    decision="$(cmd_decide)"
    [[ "$(jq -r '.use_qwen4' <<<"$decision")" == "true" ]] || return 0
    oma="$(jq -r '.disk_budget.oma_image_bytes' "$PROFILES")"
    caddy="$(jq -r '.disk_budget.caddy_image_bytes' "$PROFILES")"
    [[ "$oma" =~ ^[0-9]+$ ]] || oma=0
    [[ "$caddy" =~ ^[0-9]+$ ]] || caddy=0
    needed=$((oma + caddy))
    local install=0 prepare=0
    if [[ "$(jq -r '.backend' <<<"$decision")" == "strata" ]]; then
        install="$(jq -r '.disk_budget.strata_install_bytes // 0' "$PROFILES")"
        prepare="$(jq -r --arg q "$(jq -r '.quant' <<<"$decision")" '.quants[$q].prepare_bytes // .disk_budget.strata_prepare_bytes // 0' "$PROFILES")"
        [[ "$install" =~ ^[0-9]+$ ]] || install=0
        [[ "$prepare" =~ ^[0-9]+$ ]] || prepare=0
        if [[ "${QWEN4_MOCK_PREPARED:-0}" == "1" ]] || [[ -f "$MODEL_DIR/trunk40-$(jq -r '.quant' <<<"$decision").gguf" ]]; then
            prepare=0
        fi
        needed=$((needed + install + prepare))
    fi
    if [[ "$(jq -r '.package' <<<"$decision")" == "source" ]]; then
        strata="$(jq -r '.disk_budget.strata_source_build_bytes' "$PROFILES")"
        [[ "$strata" =~ ^[0-9]+$ ]] || strata=0
        needed=$((needed + strata))
        local have major
        major="$(jq -r '.cuda_toolkit // empty' <<<"$decision")"
        have="$(nvcc_version)"
        if [[ -z "$have" || ( -n "$major" && "$have" != "$major."* && "$have" != "$major" ) ]]; then
            cuda="$(jq -r '.disk_budget.cuda_toolkit_bytes' "$PROFILES")"
            [[ "$cuda" =~ ^[0-9]+$ ]] || cuda=0
            needed=$((needed + cuda))
        fi
    fi
    models="$(models_bytes_needed "$decision")"
    needed=$((needed + models))
    path="${MODEL_DIR}"
    [[ -d "$path" ]] || path="${HOME}"
    free="$(free_bytes "$path")"
    [[ "$free" =~ ^[0-9]+$ ]] || free=0
    if [[ "$free" -ge "$needed" ]]; then
        info "Disk preflight ok: need $((needed / 1024 / 1024 / 1024)) GiB, $((free / 1024 / 1024 / 1024)) GiB free."
        return 0
    fi
    die "Not enough free disk for the Qwen4 install. Need $((needed / 1024 / 1024 / 1024)) GiB, have $((free / 1024 / 1024 / 1024)) GiB free under ${path}. CUDA toolkit $((cuda / 1024 / 1024 / 1024)) GiB, engine source build $((strata / 1024 / 1024 / 1024)) GiB, Strata checkout and venv $((install / 1024 / 1024 / 1024)) GiB, model preparation (trunk view, pack, MTP) $((prepare / 1024 / 1024 / 1024)) GiB, OpenMonoAgent image $((oma / 1024 / 1024 / 1024)) GiB, Caddy image $((caddy / 1024 / 1024 / 1024)) GiB, model download $((models / 1024 / 1024 / 1024)) GiB. Point OPENMONO_MODELS_DIR at an existing models directory (for example \$HOME/qwen4/models) to reuse UD-IQ4_XS GGUFs you already have."
}

port_busy() {
    local port="$1"
    if [[ -n "${QWEN4_MOCK_BUSY_PORTS+x}" ]]; then
        case ",${QWEN4_MOCK_BUSY_PORTS}," in
            *,"$port",*) return 0 ;;
        esac
        return 1
    fi
    if command -v ss >/dev/null 2>&1; then
        ss -ltnH 2>/dev/null | awk '{print $4}' | grep -qE "[:.]${port}$" && return 0
    fi
    return 1
}

# Default gateway port is 47480 (scripts/lib/ports.sh; the old default collided with
# Strata's control server). If it is busy and the user did not pin a port, use the
# next free port. A pinned busy port fails.
cmd_gateway_port() {
    local explicit="${OPENMONO_GATEWAY_PORT:-}"
    local desired="${explicit:-${GATEWAY_PORT:-47480}}"
    local p
    if ! [[ "$desired" =~ ^[0-9]+$ ]]; then
        die "Gateway port '${desired}' is not a number. Set OPENMONO_GATEWAY_PORT."
    fi
    if ! port_busy "$desired"; then
        printf '%s\n' "$desired"
        return 0
    fi
    if [[ -n "$explicit" ]]; then
        die "Gateway port ${desired} is already in use. Set OPENMONO_GATEWAY_PORT to a free port (Strata's control server often holds the old default)."
    fi
    for ((p = desired + 1; p <= desired + 20; p++)); do
        if ! port_busy "$p"; then
            warn "Gateway port ${desired} is already in use. Using ${p}. Set OPENMONO_GATEWAY_PORT to choose one."
            printf '%s\n' "$p"
            return 0
        fi
    done
    die "Gateway port ${desired} is already in use and nothing in $((desired + 1))-$((desired + 20)) is free. Set OPENMONO_GATEWAY_PORT."
}

# The cmake command for the engine. The project lives in <src>/engine; the
# flags carry the ISA floor, the geometry, CUDA, Release and the GPU's arch.
build_commands() {
    local json="$1" src="$2" flags subdir target jobs
    flags="$(jq -r '.cmake_flags | map(@sh) | join(" ")' "$json")"
    subdir="$(jq -r '.source_build.cmake_source_subdir // "engine"' "$PROFILES")"
    target="$(jq -r '.source_build.cmake_target // "strata"' "$PROFILES")"
    jobs="$(nproc 2>/dev/null || echo 4)"
    printf 'cmake -S %s/%s -B %s/build %s\n' "$src" "$subdir" "$src" "$flags"
    printf 'cmake --build %s/build -j%s --target %s\n' "$src" "$jobs" "$target"
}

cmd_build_source() {
    refresh_paths
    local json="$STATE_DIR/qwen4-server.json"
    info "Source build flags: $(jq -r '.cmake_flags | join(" ")' "$json")"
    cmd_ensure_cuda
    [[ "${QWEN4_SKIP_BUILD:-0}" == "1" ]] && { info "Source build skipped"; return 0; }
    if [[ "${QWEN4_MOCK:-0}" == "1" ]]; then
        build_commands "$json" "$STRATA_SRC"
        return 0
    fi
    cmd_strata_clone
    local major
    major="$(jq -r '.cuda_toolkit // empty' "$json")"
    [[ -n "$major" ]] && nvcc_on_path "$major" >/dev/null 2>&1 || true
    mkdir -p "$STATE_DIR/logs"
    local log="$STATE_DIR/logs/strata-engine-build.log" line
    info "Building the Strata engine (10 to 20 minutes). Log: $log"
    : > "$log"
    while IFS= read -r line; do
        info "$line"
        # shellcheck disable=SC2086
        if ! eval "$line" >>"$log" 2>&1; then
            tail -n 20 "$log" >&2 || true
            die "Engine build failed. Log: $log"
        fi
    done < <(build_commands "$json" "$STRATA_SRC")
    [[ -n "$(local_engine)" ]] || die "Engine build finished but $STRATA_SRC/build/strata is missing. Log: $log"
    info "Engine built: $(local_engine)"
}

cmd_serve() {
    refresh_paths
    need_jq
    local json="$STATE_DIR/qwen4-server.json"
    [[ -f "$json" ]] || die "No Qwen4 config. Run: bash scripts/qwen4.sh prepare"
    local backend
    backend="$(jq -r '.backend' "$json")"
    if [[ "$backend" != "strata" ]]; then
        info "This profile uses llama.cpp ($(jq -r '.reason' "$json"))"
        return 0
    fi
    local port="${INFERENCE_PORT:-7474}"
    if curl -sf -m 3 "http://127.0.0.1:${port}/health" >/dev/null 2>&1; then
        info "A server already answers on port $port"
        return 0
    fi
    [[ -n "$STRATA_CONFIG" && -f "$STRATA_CONFIG" ]] || die "No Strata server config. Run: bash scripts/qwen4.sh prepare"
    local py="$STRATA_SRC/terminal/.venv/bin/python" server="$STRATA_SRC/terminal/serve/server.py"
    [[ -x "$py" && -f "$server" ]] || die "Strata control server missing in $STRATA_SRC/terminal. Run: bash scripts/qwen4.sh prepare"
    local host
    host="$(bind_host)"
    if ! bind_is_loopback "$host" && [[ -z "$(shared_api_key)" ]]; then
        die "STRATA_HOST=$host is reachable from other machines but no API key is set. Create the shared key first (openmono setup), or leave STRATA_HOST unset to bind loopback."
    fi
    # Refresh the shared key and profile settings (the key can be created after prepare).
    # bind_host() is loopback unless STRATA_HOST is set, so a previous 0.0.0.0
    # config is repaired on the next start.
    cmd_apply_config
    if [[ "$(uname -s)" == "Linux" && "${QWEN4_MOCK:-0}" != "1" ]]; then
        STRATA_HOST="$host" INFERENCE_PORT="$port" bash "$SCRIPT_DIR/strata.sh" bridge-start \
            || warn "Container relay did not start; the agent container may not reach Strata on loopback."
    fi
    info "Starting $(jq -r '.model_name' "$json") profile $(jq -r '.profile_id' "$json") on $host:$port (one slot) through Strata's server"
    mkdir -p "$STATE_DIR"
    # setsid: the server and the engine it starts share one process group, so stop ends both.
    (cd "$STRATA_SRC/terminal" && exec setsid nohup "$py" "$server" --engine strata --config "$STRATA_CONFIG" --port "$port" \
        >> "$STATE_DIR/strata-server.log" 2>&1 < /dev/null) &
    echo "$!" > "$STATE_DIR/strata.pid"
    info "PID $(cat "$STATE_DIR/strata.pid"). Log: $STATE_DIR/strata-server.log"
    local i
    for ((i = 0; i < ${QWEN4_SERVE_WAIT:-120}; i++)); do
        if curl -sf -m 3 "http://127.0.0.1:${port}/health" 2>/dev/null | grep -q '"loaded": *true'; then
            info "Healthy on port $port"
            return 0
        fi
        kill -0 "$(cat "$STATE_DIR/strata.pid")" 2>/dev/null || { tail -n 15 "$STATE_DIR/strata-server.log" >&2; die "Strata server exited. Log: $STATE_DIR/strata-server.log"; }
        sleep 5
    done
    warn "Not healthy after $(( ${QWEN4_SERVE_WAIT:-120} * 5 )) s. It may still be loading. Log: $STATE_DIR/strata-server.log"
}

cmd_stop() {
    refresh_paths
    if [[ "$(uname -s)" == "Linux" && "${QWEN4_MOCK:-0}" != "1" ]]; then
        bash "$SCRIPT_DIR/strata.sh" bridge-stop || true
    fi
    if [[ -f "$STATE_DIR/strata.pid" ]]; then
        local pid
        pid="$(cat "$STATE_DIR/strata.pid" 2>/dev/null || true)"
        if [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null; then
            kill -TERM -- "-$pid" 2>/dev/null || kill "$pid" 2>/dev/null || true
            info "Stopped pid $pid and its engine"
        fi
        rm -f "$STATE_DIR/strata.pid"
    else
        info "Qwen4 server is not running"
    fi
}

cmd_status() {
    refresh_paths
    local port="${INFERENCE_PORT:-7474}"
    if curl -sf "http://127.0.0.1:${port}/health" >/dev/null 2>&1; then
        info "healthy on port $port"
    else
        info "not healthy on port $port"
        return 1
    fi
}

cmd_logs() {
    refresh_paths
    local tail_n=100
    [[ "${1:-}" == "--tail" && -n "${2:-}" ]] && tail_n="$2"
    [[ -f "$STATE_DIR/strata-server.log" ]] || die "No log at $STATE_DIR/strata-server.log"
    tail -n "$tail_n" "$STATE_DIR/strata-server.log"
}

assert_eq() {
    local name="$1" got="$2" want="$3"
    if [[ "$got" != "$want" ]]; then
        die "FAIL $name: got [$got] want [$want]"
    fi
}

run_case() {
    # name profile status quant backend extra-jq-filter
    local name="$1" profile="$2" status="$3" quant="$4" backend="$5" filt="${6:-true}"
    local out
    out="$(cmd_decide)"
    assert_eq "$name profile" "$(jq -r '.profile_id' <<<"$out")" "$profile"
    assert_eq "$name status" "$(jq -r '.status' <<<"$out")" "$status"
    assert_eq "$name quant" "$(jq -r '.quant // empty' <<<"$out")" "$quant"
    assert_eq "$name backend" "$(jq -r '.backend' <<<"$out")" "$backend"
    if ! jq -e "$filt" <<<"$out" >/dev/null; then
        die "FAIL $name filter: $filt"
    fi
    info "ok $name"
}

cmd_self_test() {
    need_jq
    need_py
    local fails=0
    # Table contract: tested rows stay tested, scaled rows stay estimated.
    local id status
    while IFS=$'\t' read -r id status; do
        case "$id" in
            24gb-ram64|24gb-ram32|8gb-ram32|2x32gb|12gb-ram16) [[ "$status" == "tested" ]] || die "table $id must stay tested" ;;
            cpu-no-avx2) [[ "$status" == "specified" ]] || die "table $id must stay specified" ;;
            vram*|24gb-ram96|24gb-ram128|24gb-ram256|24gb-ram-low|12gb-ram32|12gb-ram64|8gb-ram64|8gb-ram96|8gb-ram128|8gb-ram256)
                [[ "$status" == "untested, estimated" ]] || die "table $id must be untested, estimated" ;;
        esac
    done < <(jq -r '.profiles[] | [.id, .status] | @tsv' "$PROFILES")
    [[ "$(jq -r '.strata_multigpu.supported' "$PROFILES")" == "true" ]] \
        || die "strata_multigpu.supported must stay true (2-GPU layer split is verified)"
    [[ "$(jq -r '.strata_multigpu.split_flag' "$PROFILES")" == "--layer-split" ]] \
        || die "strata split flag must be --layer-split"
    [[ "$(jq -r '.profiles[] | select(.id=="2x32gb") | .status' "$PROFILES")" == "tested" ]] \
        || die "2x32gb must stay tested"

    export QWEN4_MOCK=1
    export QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c"
    export QWEN4_MOCK_DISK_ROTATIONAL=0
    export QWEN4_MOCK_DISK_MBPS=1800
    export QWEN4_MOCK_CUDA=13.0
    unset OPENMONO_QWEN4_PROFILE QWEN4_PROFILE_OVERRIDE || true

    # Tested 24 GB GPU + 64 GB RAM, CUDA 13.
    export QWEN4_MOCK_RAM_GIB=62
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3090 Ti,24576,8.6"
    auto="$(cmd_decide)"
    jq -e '.use_qwen4==false and (.reason|test("Muse Glimmer"))' <<<"$auto" >/dev/null \
        || die "FAIL 24 GB auto pick must route to Glimmer: $(jq -c '{use_qwen4,reason}' <<<"$auto")"
    info "ok 24 GB auto pick routes to Glimmer"
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3090 Ti,24564,8.6"
    auto="$(cmd_decide)"
    jq -e '.use_qwen4==false and (.reason|test("Muse Glimmer"))' <<<"$auto" >/dev/null \
        || die "FAIL 24564 MiB 3090 Ti auto pick must route to Glimmer: $(jq -c '{use_qwen4,reason}' <<<"$auto")"
    info "ok 24564 MiB RTX 3090 Ti auto pick routes to Glimmer"
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3090 Ti,24576,8.6"
    export OPENMONO_QWEN4_PROFILE=24gb-ram64
    run_case "3090-64-cuda13" 24gb-ram64 tested UD-Q4_K_XL strata \
        '.package=="cuda13" and .package_file=="strata-q4-lite-0.1.77-linux-x86_64-cuda-cuda13.tar.gz" and .server.expert_cache=="auto" and .server.context==262144 and .server.prefill==8192 and .server.vram_reserve_mib==64 and .server.ple_io=="ram" and .server.spec==4 and .server.spec_min_p==0.35 and .server.lock_expert_arena==false and (.argv|index("--parallel")|not) and (.argv|index("--expert-cache")) and (.argv|index("--ple-io")) and .mtp_drafter.revision=="e45bb9529f2e6c3f4c2c91984926a3e1619f296d" and .mtp_drafter.experts=="q8_0" and (.model_shards|map(.sha256|length==64)|all) and (.model_shards[0].url|test("resolve/400b9113d44de8dfb8541a690aebbeaf8f597d3b/UD-Q4_K_XL/")) and .strata_version=="0.2.29" and .engine_version=="0.1.77"'

    # Same box, driver only speaks CUDA 12.
    export QWEN4_MOCK_CUDA=12.4
    OPENMONO_QWEN4_PROFILE=24gb-ram64 run_case "3090-64-cuda12" 24gb-ram64 tested UD-Q4_K_XL strata '.package=="cuda12"'
    export QWEN4_MOCK_CUDA=13.0

    # Driver too old for either package.
    export QWEN4_MOCK_CUDA=11.8
    unset OPENMONO_QWEN4_PROFILE
    OPENMONO_QWEN4_PROFILE=24gb-ram64 run_case "3090-cuda11" llama fallback "" llama '.use_qwen4==false and (.reason|test("cuda12"))'
    export QWEN4_MOCK_CUDA=13.0

    # No AVX2 on the tested GPU: keep the 24 GB server row, build from source.
    export QWEN4_MOCK_CPUFLAGS="avx fma f16c"
    OPENMONO_QWEN4_PROFILE=24gb-ram64 run_case "3090-no-avx2" 24gb-ram64 tested UD-Q4_K_XL strata \
        '.package=="source" and (.cmake_flags|index("-DSTRATA_ISA_FLOOR=avx")) and (.cmake_flags|index("-DSTRATA_GEOMETRY=q4_lite")) and (.reason|test("FMA yes")) and (.reason|test("F16C yes")) and (.reason|test("AVX2 no"))'
    export QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c"

    # RAM scales the expert cache. Context stays 262144. Names are not consulted.
    export QWEN4_MOCK_RAM_GIB=90
    export QWEN4_MOCK_GPUS="Some 24GB Card,24576"
    OPENMONO_QWEN4_PROFILE=24gb-ram96 run_case "ram96" 24gb-ram96 "untested, estimated" UD-IQ4_XS strata \
        '.server.expert_cache==15360 and .server.context==262144 and .server.prefill==8192'
    export QWEN4_MOCK_RAM_GIB=120
    OPENMONO_QWEN4_PROFILE=24gb-ram128 run_case "ram128" 24gb-ram128 "untested, estimated" UD-IQ4_XS strata '.server.expert_cache==20480 and .server.context==262144'
    export QWEN4_MOCK_RAM_GIB=240
    OPENMONO_QWEN4_PROFILE=24gb-ram256 run_case "ram256" 24gb-ram256 "untested, estimated" UD-IQ4_XS strata '.server.expert_cache==30720 and .server.context==262144'
    export QWEN4_MOCK_RAM_GIB=64
    OPENMONO_QWEN4_PROFILE=24gb-ram64 run_case "ram64-exact" 24gb-ram64 tested UD-Q4_K_XL strata '.server.expert_cache=="auto"'

    # 24 GB-class GPU below the tested 64 GB RAM bar. RAM is reported GiB (a 32 GB
    # box reports ~30). 28-55 is 24gb-ram32 (tested under a 28 GiB memory cap: the 64 GB
    # block with MTP on at spec 4, plus a resident budget from RAM, 16 across the band);
    # under 28 is 24gb-ram-low with no RAM floor and a resident budget sized from RAM.
    export QWEN4_MOCK_RAM_GIB=44
    OPENMONO_QWEN4_PROFILE=24gb-ram32 run_case "ram48" 24gb-ram32 tested UD-Q4_K_XL strata \
        '.server.expert_cache=="auto" and .server.context==262144 and .server.prefill==8192 and .server.ple_io=="ram" and .server.spec==4 and (.server|has("mtp_mode")|not) and (.server.spec_min_p==null) and (.argv|index("--spec-min-p")|not) and (.strata_setup_args|index("--mtp")) as $m | .strata_setup_args[$m+1]=="on" and .server.stream_experts==true and .server.resident_budget_gib==16 and (.server|has("resident_budget_from_ram")|not)'
    export QWEN4_MOCK_RAM_GIB=30
    OPENMONO_QWEN4_PROFILE=24gb-ram32 run_case "ram30" 24gb-ram32 tested UD-Q4_K_XL strata \
        '.server.context==262144 and .server.resident_budget_gib==16 and (.argv|index("--resident-budget-gib")) as $i | .argv[$i+1]=="16" and (.strata_setup_args|index("--resident-budget-gib")) as $j | .strata_setup_args[$j+1]=="16"'
    export QWEN4_MOCK_RAM_GIB=28
    OPENMONO_QWEN4_PROFILE=24gb-ram32 run_case "ram28-boundary" 24gb-ram32 tested UD-Q4_K_XL strata \
        '.server.context==262144 and .server.resident_budget_gib==16 and (.argv|index("--resident-budget-gib")) as $i | .argv[$i+1]=="16" and (.strata_setup_args|index("--resident-budget-gib")) as $j | .strata_setup_args[$j+1]=="16"'
    export QWEN4_MOCK_RAM_GIB=55
    OPENMONO_QWEN4_PROFILE=24gb-ram32 run_case "ram55" 24gb-ram32 tested UD-Q4_K_XL strata '.server.expert_cache=="auto" and .server.resident_budget_gib==16'
    export QWEN4_MOCK_RAM_GIB=27
    OPENMONO_QWEN4_PROFILE=24gb-ram-low run_case "ram27-boundary" 24gb-ram-low "untested, estimated" UD-IQ4_XS strata \
        '.server.expert_cache=="auto" and .server.context==131072 and .server.prefill==4096 and .server.ple_io=="mmap" and .server.spec==3 and .server.mtp_experts=="q4_0" and .server.stream_experts==true and .server.resident_budget_gib==16 and (.server|has("resident_budget_from_ram")|not)'
    export QWEN4_MOCK_RAM_GIB=24
    OPENMONO_QWEN4_PROFILE=24gb-ram-low run_case "ram-low-24" 24gb-ram-low "untested, estimated" UD-IQ4_XS strata \
        '.server.resident_budget_gib==15 and (.argv|index("--resident-budget-gib")) as $i | .argv[$i+1]=="15" and (.strata_setup_args|index("--resident-budget-gib")) as $j | .strata_setup_args[$j+1]=="15"'
    export QWEN4_MOCK_RAM_GIB=16
    OPENMONO_QWEN4_PROFILE=24gb-ram-low run_case "ram-low-16" 24gb-ram-low "untested, estimated" UD-IQ4_XS strata \
        '.server.spec==3 and .server.context==131072 and .server.resident_budget_gib==7 and (.argv|index("--resident-budget-gib")) as $i | .argv[$i+1]=="7"'
    export QWEN4_MOCK_RAM_GIB=8
    OPENMONO_QWEN4_PROFILE=24gb-ram-low run_case "ram-low-8" 24gb-ram-low "untested, estimated" UD-IQ4_XS strata \
        '.server.spec==3 and .server.resident_budget_gib==2 and (.strata_setup_args|index("--resident-budget-gib")) as $j | .strata_setup_args[$j+1]=="2"'
    export QWEN4_MOCK_RAM_GIB=56
    OPENMONO_QWEN4_PROFILE=24gb-ram64 run_case "ram56-boundary" 24gb-ram64 tested UD-Q4_K_XL strata '.server.expert_cache=="auto"'
    unset OPENMONO_QWEN4_PROFILE

    # 12-19 GB cards with 28+ GiB: the gap rows (scaled from the 8 GB rows). The
    # RTX 3060 12 GB is excluded (exclude_gpu) and keeps its Inkling profile.
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 4070,12282"
    export QWEN4_MOCK_RAM_GIB=30
    run_case "12gb-ram32" 12gb-ram32 "untested, estimated" UD-Q4_K_XL strata \
        '.server.context==65536 and .server.prefill==2048 and .server.ple_io=="direct" and .server.spec==3 and .server.resident_budget_gib==18'
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3060,12288"
    run_case "3060-ram30-excluded" llama fallback "" llama '.use_qwen4==false'
    export QWEN4_MOCK_RAM_GIB=62
    run_case "3060-ram62-excluded" llama fallback "" llama '.use_qwen4==false'
    export QWEN4_MOCK_RAM_GIB=24
    run_case "3060-ram24" 12gb-ram16 tested UD-IQ4_XS strata '.server.context==32768'
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3090 Ti,24576"

    # Tested 8 GB + 32 GB RAM.
    export QWEN4_MOCK_RAM_GIB=30
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3070,8192"
    run_case "3070-32" 8gb-ram32 tested UD-Q4_K_XL strata \
        '.server.context==65536 and .server.prefill==2048 and .server.expert_cache==null and .server.resident_budget_gib==18 and .server.spec==3 and .server.ple_io=="direct" and .server.mmap_experts==true and .server.vram_reserve_mib==512 and .server.lock_expert_arena==false and (.argv|index("--expert-cache")|not) and (.argv|index("--lock-expert-arena")|not) and (.argv|index("--resident-budget-gib")) and (.argv|index("--mmap-experts")) and .mtp_drafter.experts=="q8_0"'
    export QWEN4_MOCK_RAM_GIB=15
    run_case "3070-16ram" llama fallback "" llama '.use_qwen4==false'

    # 8 GB GPU, more RAM: full context, bigger resident budget, cache stays default.
    export QWEN4_MOCK_RAM_GIB=62
    run_case "8gb-ram64" 8gb-ram64 "untested, estimated" UD-Q4_K_XL strata \
        '.server.context==262144 and .server.resident_budget_gib==40 and .server.expert_cache==null and .server.prefill==2048 and .server.lock_expert_arena==false'
    export QWEN4_MOCK_RAM_GIB=90
    run_case "8gb-ram96" 8gb-ram96 "untested, estimated" UD-Q4_K_XL strata '.server.resident_budget_gib==56 and .server.context==262144'
    export QWEN4_MOCK_RAM_GIB=120
    run_case "8gb-ram128" 8gb-ram128 "untested, estimated" UD-Q4_K_XL strata '.server.resident_budget_gib==80'
    export QWEN4_MOCK_RAM_GIB=250
    run_case "8gb-ram256" 8gb-ram256 "untested, estimated" UD-Q4_K_XL strata '.server.resident_budget_gib==120'

    # Total VRAM tiers. Product names do not matter.
    export QWEN4_MOCK_RAM_GIB=64
    export QWEN4_MOCK_GPUS="Not A Named Card,49140"
    OPENMONO_QWEN4_PROFILE=vram48 run_case "vram48" vram48 "untested, estimated" UD-Q4_K_XL strata \
        '.server.context==262144 and .server.lock_expert_arena==true and .server.stream_experts==false and .server.model_resident=="vram"'
    export QWEN4_MOCK_GPUS="Card,65536"
    OPENMONO_QWEN4_PROFILE=vram64 run_case "vram64" vram64 "untested, estimated" UD-Q4_K_XL strata '.quant_label=="UD-Q4_K_XL" and .server.context==262144'
    export QWEN4_MOCK_GPUS="Card,81920"
    OPENMONO_QWEN4_PROFILE=vram80plus run_case "vram80" vram80plus "untested, estimated" UD-Q4_K_XL strata '.quant_label=="UD-Q4_K_XL"'
    export QWEN4_MOCK_GPUS="Card,98304"
    OPENMONO_QWEN4_PROFILE=vram80plus run_case "vram96" vram80plus "untested, estimated" UD-Q4_K_XL strata '.server.context==262144'
    export QWEN4_MOCK_RAM_GIB=128
    export QWEN4_MOCK_GPUS="Card,131072"
    OPENMONO_QWEN4_PROFILE=vram80plus run_case "vram128" vram80plus "untested, estimated" UD-Q4_K_XL strata 'true'

    # 2x 32 GB (V100 class): tested Strata layer split, UD-IQ4_XS, cuda12 on sm_70.
    export QWEN4_MOCK_RAM_GIB=128
    export QWEN4_MOCK_CUDA=12.2
    export QWEN4_MOCK_GPUS=$'Tesla V100,32768,7.0\nTesla V100,32768,7.0'
    OPENMONO_QWEN4_PROFILE=2x32gb run_case "2x32" 2x32gb tested UD-Q4_K_XL strata \
        '.package=="cuda12" and .server.context==262144 and .server.prefill==512 and .server.spec==4 and .server.spec_min_p==0.35 and .server.ple_io=="ram" and (.server.reasoning_budget_tokens==null) and .server.layer_split=="auto" and (.server.batch==null) and .server.kv=="int8" and (.argv|index("--layer-split")) and (.argv|index("--batch")|not) and (.argv|index("--reasoning-budget-tokens")|not) and (.argv|index("--parallel")|not) and (.argv|index("--tensor-split")|not) and (.reason|test("layer split"))'
    # A CUDA 13 driver still selects cuda12 for sm_70.
    export QWEN4_MOCK_CUDA=13.0
    OPENMONO_QWEN4_PROFILE=2x32gb run_case "2x32-sm70-cuda12" 2x32gb tested UD-Q4_K_XL strata '.package=="cuda12"'
    export QWEN4_MOCK_CUDA=13.0
    # Four GPUs are past the verified 2-GPU Strata split, and Q8 stays single-card.
    export QWEN4_MOCK_GPUS=$'GPU A,24576\nGPU B,24576\nGPU C,24576\nGPU D,24576'
    run_case "4x24" llama fallback "" llama '.use_qwen4==false'
    # Two 24 GB cards are not the tested 2x 32 GB row, and the high quant rows are single-card.
    export QWEN4_MOCK_GPUS=$'GPU A,24576\nGPU B,24576'
    run_case "2x24" llama fallback "" llama '.use_qwen4==false'
    # Strata unusable (driver older than cuda12): llama.cpp tensor split keeps the 2x32 quant.
    export QWEN4_MOCK_CUDA=11.4
    export QWEN4_MOCK_GPUS=$'Tesla V100,32768,7.0\nTesla V100,32768,7.0'
    OPENMONO_QWEN4_PROFILE=2x32gb run_case "2x32-old-cuda" 2x32gb tested UD-Q4_K_XL llama \
        '.backend=="llama" and .tensor_split=="32768,32768" and (.reason|test("llama.cpp")) and (.reason|test("tensor split"))'
    export QWEN4_MOCK_CUDA=13.0

    # Two small GPUs are not a Qwen4 tier.
    export QWEN4_MOCK_GPUS=$'GPU A,8192\nGPU B,8192'
    run_case "2x8" llama fallback "" llama '.use_qwen4==false'

    # 16 GB VRAM and a non-3060 12 GB card with 64 GB RAM use the 12gb-ram64 gap row.
    export QWEN4_MOCK_GPUS="GPU,16384"
    export QWEN4_MOCK_RAM_GIB=64
    run_case "16gb" 12gb-ram64 "untested, estimated" UD-Q4_K_XL strata '.server.context==262144'
    export QWEN4_MOCK_GPUS="GPU,12288"
    export QWEN4_MOCK_RAM_GIB=64
    run_case "12gb-ram64" 12gb-ram64 "untested, estimated" UD-Q4_K_XL strata '.server.context==262144 and .server.resident_budget_gib==40'
    # Tested 12 GB GPU + 16 GB RAM. AVX2 uses the shipped package. No AVX2 builds from source.
    export QWEN4_MOCK_RAM_GIB=16
    export QWEN4_MOCK_CUDA=12.4
    export QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c"
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3060,12288,8.6"
    run_case "12gb-ram16-avx2" 12gb-ram16 tested UD-IQ4_XS strata \
        '.package=="cuda12" and .server.context==32768 and .client.context_size==24576 and .client.max_output_tokens==6144 and .server.expert_cache=="auto" and .server.prefill=="auto" and .server.ple_io=="mmap" and .server.mtp_experts=="q4_0" and .mtp_drafter.experts=="q4_0" and .server.spec==3 and .server.spec_min_p==0.35 and .server.vram_reserve_mib==64 and .server.lock_expert_arena==false and (.argv|index("--expert-cache")) and (.argv|index("--ple-io")) and (.argv|index("--mtp-q4")|not) and (.argv|index("--vram-reserve-mib")) and (.argv|index("--lock-expert-arena")|not) and (.cmake_flags|length==0)'
    export QWEN4_MOCK_CUDA=13.0
    run_case "12gb-ram16-avx2-cuda13" 12gb-ram16 tested UD-IQ4_XS strata '.package=="cuda13"'
    export QWEN4_MOCK_CPUFLAGS="avx fma"
    export QWEN4_MOCK_CUDA=12.2
    run_case "12gb-ram16-no-avx2" 12gb-ram16 tested UD-IQ4_XS strata \
        '.package=="source" and (.cmake_flags|index("-DSTRATA_ISA_FLOOR=avx")) and (.cmake_flags|index("-DSTRATA_GEOMETRY=q4_lite")) and (.cmake_flags|index("-DSTRATA_NATIVE_EXPERTS=ON")) and (.cmake_flags|index("-DSTRATA_Q6K_EXPERTS=ON"))'
    export QWEN4_MOCK_RAM_GIB=14
    run_case "12gb-ram14" 12gb-ram16 tested UD-IQ4_XS strata '.status=="tested"'
    export QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c"
    export QWEN4_MOCK_CUDA=13.0
    export QWEN4_MOCK_RAM_GIB=64

    # Slow disk and a slow measured SSD both keep llama.cpp.
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3090 Ti,24576"
    export QWEN4_MOCK_RAM_GIB=62
    export QWEN4_MOCK_DISK_ROTATIONAL=1
    export QWEN4_MOCK_DISK_MBPS=80
    run_case "hdd" llama fallback "" llama '.slow_disk==true and (.reason|test("Slow disk")) and .use_qwen4==false'
    export QWEN4_MOCK_DISK_ROTATIONAL=0
    export QWEN4_MOCK_DISK_MBPS=90
    run_case "slow-ssd" llama fallback "" llama '.slow_disk==true and .use_qwen4==false'
    export QWEN4_MOCK_DISK_MBPS=1800

    # CPU paths.
    export QWEN4_MOCK_GPUS=""
    export QWEN4_MOCK_CPUFLAGS="avx fma"
    export QWEN4_MOCK_RAM_GIB=32
    run_case "cpu-no-avx2" cpu-no-avx2 specified UD-IQ4_XS strata \
        '.package=="source" and (.cmake_flags|index("-DSTRATA_ISA_FLOOR=avx")) and (.cmake_flags|index("-DSTRATA_GEOMETRY=q4_lite"))'
    export QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c"
    run_case "cpu-avx2" llama fallback "" llama '.use_qwen4==false'

    # Override beats detection. Unknown id fails.
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3090 Ti,24576"
    export QWEN4_MOCK_RAM_GIB=62
    export OPENMONO_QWEN4_PROFILE=8gb-ram32
    run_case "override-8gb" 8gb-ram32 tested UD-Q4_K_XL strata '.override==true and (.reason|test("Override"))'
    export OPENMONO_QWEN4_PROFILE=vram80plus
    run_case "override-vram80" vram80plus "untested, estimated" UD-Q4_K_XL strata '.override==true'
    export OPENMONO_QWEN4_PROFILE=llama
    run_case "override-llama" llama fallback "" llama '.override==true and .use_qwen4==false'
    export OPENMONO_QWEN4_PROFILE=not-a-profile
    if cmd_decide >/dev/null 2>/tmp/qwen4-selftest.err; then
        die "FAIL unknown override should exit 2"
    fi
    info "ok unknown override"
    unset OPENMONO_QWEN4_PROFILE

    # render writes the tested client settings and does not keep reasoning_effort.
    local dir
    dir="$(mktemp -d)"
    OPENMONO_STATE_DIR="$dir" OPENMONO_SETTINGS_FILE="$dir/settings.json" \
        QWEN4_MOCK=1 QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3070,8192" \
        QWEN4_MOCK_RAM_GIB=30 QWEN4_MOCK_CUDA=13.0 \
        QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c" QWEN4_MOCK_DISK_ROTATIONAL=0 QWEN4_MOCK_DISK_MBPS=1800 \
        cmd_render >/dev/null
    jq -e '.llm.temperature == 1 and .llm.top_p == 0.95 and .llm.top_k == 20 and .llm.presence_penalty == 0 and .llm.max_output_tokens == 16384' "$dir/settings.json" >/dev/null \
        || die "FAIL settings sampler $(jq -c .llm "$dir/settings.json")"
    assert_eq "settings slots" "$(jq -r '.inference.parallel_slots' "$dir/settings.json")" "1"
    assert_eq "settings concurrent" "$(jq -r '.llm.max_concurrent_requests' "$dir/settings.json")" "1"
    jq -e '.llm | has("reasoning_effort") | not' "$dir/settings.json" >/dev/null \
        || die "FAIL settings must omit reasoning_effort"
    jq -e '.argv | index("--parallel") | not' "$dir/qwen4-server.json" >/dev/null \
        || die "FAIL server argv must not pass --parallel"
    rm -rf "$dir"
    info "ok render settings"

    # No-AVX2 auto-pick must plan a CUDA toolkit install before cmake.
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3060,12288,8.6"
    export QWEN4_MOCK_RAM_GIB=14
    export QWEN4_MOCK_CUDA=13.0
    export QWEN4_MOCK_CPUFLAGS="avx fma"
    export QWEN4_MOCK_DISK_ROTATIONAL=0
    export QWEN4_MOCK_DISK_MBPS=445
    unset QWEN4_MOCK_NVCC_VERSION OPENMONO_QWEN4_PROFILE || true
    local cuda_plan
    cuda_plan="$(cmd_ensure_cuda | tail -n 1)"
    assert_eq "no-avx2 cuda plan" "$cuda_plan" "install-cuda-13"
    export QWEN4_MOCK_NVCC_VERSION=13.0
    cuda_plan="$(cmd_ensure_cuda | tail -n 1)"
    assert_eq "nvcc already 13" "$cuda_plan" "cuda-ok-13"
    info "ok cuda toolkit"
    unset QWEN4_MOCK_NVCC_VERSION

    # Low disk aborts and names the shortfall. Reusing a models dir drops the GGUF.
    export QWEN4_MOCK_FREE_BYTES=$((5 * 1024 * 1024 * 1024))
    # Subshell: die() calls exit, which must not abort this self-test.
    if bash "$0" disk-preflight >/tmp/qwen4-disk.out 2>/tmp/qwen4-disk.err; then
        die "FAIL low disk should abort"
    fi
    grep -q "Not enough free disk" /tmp/qwen4-disk.err || die "FAIL low disk message missing"
    grep -q "have 5 GiB free" /tmp/qwen4-disk.err || die "FAIL low disk free space not reported"
    info "ok low disk"
    # Reused shards still need room for Strata's trunk view, pack and MTP runtime.
    export QWEN4_MOCK_MODELS_PRESENT=1
    export QWEN4_MOCK_FREE_BYTES=$((20 * 1024 * 1024 * 1024))
    if bash "$0" disk-preflight >/tmp/qwen4-disk.out 2>/tmp/qwen4-disk.err; then
        die "FAIL reused shards without room to prepare should abort"
    fi
    grep -q "model preparation" /tmp/qwen4-disk.err || die "FAIL preflight must name model preparation"
    export QWEN4_MOCK_FREE_BYTES=$((45 * 1024 * 1024 * 1024))
    if ! cmd_disk_preflight >/tmp/qwen4-disk.out 2>/tmp/qwen4-disk.err; then
        die "FAIL reused shards with 45 GiB should fit: $(cat /tmp/qwen4-disk.err)"
    fi
    export QWEN4_MOCK_PREPARED=1
    export QWEN4_MOCK_FREE_BYTES=$((20 * 1024 * 1024 * 1024))
    if ! cmd_disk_preflight >/tmp/qwen4-disk.out 2>/tmp/qwen4-disk.err; then
        die "FAIL reused prepared models should fit: $(cat /tmp/qwen4-disk.err)"
    fi
    info "ok reused models"
    unset QWEN4_MOCK_MODELS_PRESENT QWEN4_MOCK_FREE_BYTES QWEN4_MOCK_PREPARED

    # Default gateway port is busy. Pick the next free port.
    export QWEN4_MOCK_BUSY_PORTS=47480
    unset OPENMONO_GATEWAY_PORT GATEWAY_PORT || true
    assert_eq "gateway moves off 47480" "$(cmd_gateway_port 2>/tmp/qwen4-port.err)" "47481"
    grep -q "47480 is already in use" /tmp/qwen4-port.err || die "FAIL gateway warning missing"
    export OPENMONO_GATEWAY_PORT=47480
    if bash "$0" gateway-port >/dev/null 2>/tmp/qwen4-port.err; then
        die "FAIL pinned busy gateway port should fail"
    fi
    grep -q "already in use" /tmp/qwen4-port.err || die "FAIL pinned port message missing"
    info "ok gateway port"
    unset OPENMONO_GATEWAY_PORT QWEN4_MOCK_BUSY_PORTS

    unset STRATA_HOST || true
    assert_eq "qwen4 bind defaults to loopback" "$(bind_host)" "127.0.0.1"
    STRATA_HOST=0.0.0.0
    assert_eq "qwen4 bind opt-in exposes the port" "$(bind_host)" "0.0.0.0"
    unset STRATA_HOST
    info "ok strata bind"

    # Tested 12gb-ram16 shape (RTX 3060 12 GB sm_86, 14 GiB RAM, no AVX2, CUDA 13 driver).
    export QWEN4_MOCK_GPUS="NVIDIA GeForce RTX 3060,12288,8.6"
    export QWEN4_MOCK_RAM_GIB=14
    export QWEN4_MOCK_CUDA=13.0
    export QWEN4_MOCK_CPUFLAGS="avx fma"
    local d
    d="$(cmd_decide)"
    assert_eq "3060-no-avx2 profile" "$(jq -r '.profile_id' <<<"$d")" "12gb-ram16"
    assert_eq "3060-no-avx2 package" "$(jq -r '.package' <<<"$d")" "source"
    assert_eq "3060-no-avx2 cuda arch" "$(jq -r '.cuda_arch' <<<"$d")" "86-real"
    jq -e '(.cmake_flags|index("-DSTRATA_ENABLE_CUDA=ON")) and (.cmake_flags|index("-DCMAKE_BUILD_TYPE=Release")) and (.cmake_flags|index("-DSTRATA_BUILD_TESTS=OFF")) and (.cmake_flags|index("-DCMAKE_CUDA_ARCHITECTURES=86-real")) and (.cmake_flags|index("-DSTRATA_ISA_FLOOR=avx")) and (.cmake_flags|index("-DSTRATA_GEOMETRY=q4_lite"))' <<<"$d" >/dev/null \
        || die "FAIL 3060-no-avx2 cmake flags: $(jq -c '.cmake_flags' <<<"$d")"
    assert_eq "3060-no-avx2 strata setup args" "$(jq -r '.strata_setup_args | join(" ")' <<<"$d")" \
        "--family qwen4-35b-a3b --model UD-IQ4_XS --context 32768 --kv int8 --vision no --parallel 1 --mtp on --cuda 13"
    assert_eq "3060-no-avx2 no mtp-q4 flag" "$(jq -r '.argv | index("--mtp-q4") // "none"' <<<"$d")" "none"
    assert_eq "3060-no-avx2 drafter" "$(jq -r '.mtp_drafter | "\(.revision) \(.experts)"' <<<"$d")" "e45bb9529f2e6c3f4c2c91984926a3e1619f296d q4_0"
    local tdir
    tdir="$(mktemp -d)"
    (
        export OPENMONO_STATE_DIR="$tdir/state"
        unset OPENMONO_MODELS_DIR QWEN4_MODELS_DIR QWEN4_MODEL_DIR QWEN4_STRATA_SRC QWEN4_SRC_DIR QWEN4_STRATA_CONFIG
        refresh_paths
        [[ "$MODEL_DIR" == "$REPO_DIR/models" ]] || die "FAIL default models dir $MODEL_DIR (want $REPO_DIR/models, shared with install.sh)"
        cmd_render >/dev/null
        build_commands "$STATE_DIR/qwen4-server.json" /src > "$tdir/build.txt"
        grep -q "^cmake -S /src/engine -B /src/build " "$tdir/build.txt" || die "FAIL cmake source dir: $(head -1 "$tdir/build.txt")"
        grep -q "'-DCMAKE_CUDA_ARCHITECTURES=86-real'" "$tdir/build.txt" || die "FAIL cmake arch flag"
        grep -q -- "--target strata$" "$tdir/build.txt" || die "FAIL cmake target"
        cmd_strata_setup > "$tdir/setup.txt"
        grep -q -- "--gguf-dir $REPO_DIR/models --data-dir $tdir/state/strata-data --port 7474 --yes --no-start --no-browser" "$tdir/setup.txt" \
            || die "FAIL strata setup argv: $(cat "$tdir/setup.txt")"
        # apply-config: the profile's flags go in, file flags stay, the key never prints.
        cat > "$tdir/cfg.json" <<'CFG'
{"exe": "component:strata-q4-lite", "args": ["--pack", "/p", "--kv", "int4", "--max-context", "8192", "--expert-cache", "3000", "--vram-reserve-mib", "512", "--spec", "2", "--parallel", "2"], "host": "127.0.0.1", "api_key": ""}
CFG
        QWEN4_TEST_KEY="sk-selftest" python3 "$SELECT_PY" apply-config --config "$tdir/cfg.json" \
            --decision "$STATE_DIR/qwen4-server.json" --exe /src/build/strata --host 0.0.0.0 --key-env QWEN4_TEST_KEY > "$tdir/apply.txt"
        grep -q "sk-selftest" "$tdir/apply.txt" && die "FAIL apply-config printed the key"
        jq -e '.exe=="/src/build/strata" and .host=="0.0.0.0" and .api_key=="sk-selftest"
            and (.args|index("--pack")) and (.args[(.args|index("--kv"))+1]=="int8")
            and (.args[(.args|index("--max-context"))+1]=="32768")
            and (.args[(.args|index("--expert-cache"))+1]=="3000")
            and (.args[(.args|index("--vram-reserve-mib"))+1]=="512")
            and (.args[(.args|index("--spec"))+1]=="2")
            and .qwen4_mtp_spec==3
            and (.args|index("--lock-expert-arena")|not)
            and (.args|index("--parallel")|not) and (.args|index("--mtp-q4")|not)' "$tdir/cfg.json" >/dev/null \
            || die "FAIL apply-config result: $(jq -c '.args' "$tdir/cfg.json")"
        [[ "$(stat -c %a "$tdir/cfg.json")" == "600" ]] || die "FAIL apply-config must leave the config 0600"
        # The drafter step plans the Dec 7 revision with q4_0 experts on this row.
        cmd_mtp_drafter > "$tdir/drafter.txt"
        grep -q "mtp-drafter e45bb9529f2e6c3f4c2c91984926a3e1619f296d experts=q4_0" "$tdir/drafter.txt" \
            || die "FAIL drafter plan: $(cat "$tdir/drafter.txt")"
        cp "$STATE_DIR/qwen4-server.json" "$tdir/server.keep"
        # q8_0 experts: Strata 0.2.29's setup already builds the layer, so the step is a no-op.
        jq '.mtp_drafter.experts="q8_0"' "$tdir/server.keep" > "$STATE_DIR/qwen4-server.json"
        cmd_mtp_drafter > "$tdir/drafter.txt" 2>&1
        grep -q "Nothing to rebuild" "$tdir/drafter.txt" && ! grep -q "^mtp-drafter " "$tdir/drafter.txt" \
            || die "FAIL q8_0 drafter step must be a no-op: $(cat "$tdir/drafter.txt")"
        cp "$tdir/server.keep" "$STATE_DIR/qwen4-server.json"
        # sha256 check: a file with the right size and another hash is refused.
        printf 'abc' > "$tdir/f.bin"
        sha_ok "$tdir/f.bin" "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" || die "FAIL sha_ok on the right hash"
        sha_ok "$tdir/f.bin" "0000000000000000000000000000000000000000000000000000000000000000" && die "FAIL sha_ok accepted a wrong hash"
        sha_ok "$tdir/f.bin" "" || die "FAIL sha_ok must accept an empty expectation"
        fetch_one "file://$tdir/f.bin" "$tdir/ok.bin" 3 "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" >/dev/null 2>&1 \
            || die "FAIL fetch_one with a good sha"
        ( fetch_one "file://$tdir/f.bin" "$tdir/bad.bin" 3 "0000000000000000000000000000000000000000000000000000000000000000" >/dev/null 2>&1 ) \
            && die "FAIL fetch_one accepted a wrong sha"
        [[ ! -e "$tdir/bad.bin" ]] || die "FAIL fetch_one kept a file with a wrong sha"
    ) || die "FAIL 3060-no-avx2 install plan"
    rm -rf "$tdir"
    info "ok 3060-no-avx2 install plan (12gb-ram16, source build, Strata setup, shared models dir)"

    # 7940HS iGPU: December 2026 auto pick is Glimmer. The Qwen4 IQ4_XS and Q4_K_XL
    # rows are opt-in and still run on the Docker Vulkan image.
    (
        export QWEN4_MOCK_GPUS="" QWEN4_MOCK_RAM_GIB=33 QWEN4_MOCK_AMD_IGPU=1 QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c"
        local auto forced
        auto="$(AMD_IGPU_MODE=0 cmd_decide)"
        assert_eq "iGPU without Vulkan mode: no Qwen4" "$(jq -r '.use_qwen4' <<<"$auto")" "false"
        auto="$(AMD_IGPU_MODE=1 cmd_decide)"
        jq -e '.use_qwen4==false and (.reason|test("Muse Glimmer"))' <<<"$auto" >/dev/null \
            || die "FAIL iGPU auto pick must route to Glimmer: $(jq -c '{use_qwen4,reason,profile_id}' <<<"$auto")"
        forced_iq4="$(AMD_IGPU_MODE=1 OPENMONO_QWEN4_PROFILE=7940hs-vulkan-iq4 cmd_decide)"
        jq -e '.profile_id=="7940hs-vulkan-iq4" and .backend=="llama" and .quant=="UD-IQ4_XS" and .server.context==131072 and .server.kv=="q8_0" and .parallel_slots==1 and .server.parallel_slots==1 and .client.context_size==122880 and .client.max_output_tokens==8192 and .llama_native==null and (.docker.args|index("draft-mtp")) and .docker.load_mode=="mmap" and (.docker.args|index("--lazy-mode"))' <<<"$forced_iq4" >/dev/null \
            || die "FAIL iGPU opt-in IQ4 row: $(jq -c '{profile_id,backend,quant,server}' <<<"$forced_iq4")"
        forced="$(AMD_IGPU_MODE=1 OPENMONO_QWEN4_PROFILE=7940hs-vulkan cmd_decide)"
        jq -e '.profile_id=="7940hs-vulkan" and .backend=="llama" and .use_qwen4==true and .quant=="UD-Q4_K_XL"
            and .server.context==65536 and .server.kv=="f16" and .server.parallel_slots==1 and .parallel_slots==1
            and .client.context_size==57344 and .client.max_output_tokens==8192
            and .package==null and (.argv|length==0) and .llama_native==null
            and .docker.image_key=="llama_vulkan" and .docker.min_build==13119 and .docker.load_mode=="mmap"
            and (.docker.args|index("draft-mtp")) and (.docker.args|index("--spec-draft-n-max"))
            and (.reason|test("qwen4-brick")|not)' <<<"$forced" >/dev/null \
            || die "FAIL Q4_K_XL iGPU decision: $(jq -c '{profile_id,backend,quant,package,server,docker}' <<<"$forced")"
        assert_eq "Q4_K_XL iGPU load mode" "$(AMD_IGPU_MODE=1 OPENMONO_QWEN4_PROFILE=7940hs-vulkan cmd_detect | sed -n 's/^QWEN4_DOCKER_LOAD_MODE=//p')" "mmap"
    ) || die "FAIL 7940HS iGPU profiles"
    info "ok 7940HS iGPU profiles (Glimmer auto, Qwen4 rows opt-in)"

    info "self-test ok"
}

case "${1:-help}" in
    probe)         shift; cmd_probe "$@" ;;
    decide)        shift; cmd_decide "$@" ;;
    detect)        shift; cmd_detect "$@" ;;
    render)        shift; cmd_render "$@" ;;
    prepare|install) shift; cmd_prepare "$@" ;;
    ensure-cuda)   shift; cmd_ensure_cuda "$@" ;;
    build-engine)  shift; cmd_build_source "$@" ;;
    strata-setup)  shift; cmd_strata_setup "$@" ;;
    apply-config)  shift; cmd_apply_config "$@" ;;
    disk-preflight) shift; cmd_disk_preflight "$@" ;;
    gateway-port)  shift; cmd_gateway_port "$@" ;;
    fetch-weights) shift; cmd_fetch_weights "$@" ;;
    mtp-drafter)   shift; cmd_mtp_drafter "$@" ;;
    serve|start)   shift; cmd_serve "$@" ;;
    stop)          shift; cmd_stop "$@" ;;
    status)        shift; cmd_status "$@" ;;
    logs)          shift; cmd_logs "$@" ;;
    self-test)     shift; cmd_self_test "$@" ;;
    help|--help|-h|*)
        sed -n '2,/^set -euo pipefail$/p' "$0" | sed 's/^# \?//'
        ;;
esac
