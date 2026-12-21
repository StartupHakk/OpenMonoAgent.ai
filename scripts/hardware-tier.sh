#!/usr/bin/env bash
# OpenMonoAgent.ai hardware-tier detector.
#   hardware-tier.sh probe     hardware JSON
#   hardware-tier.sh decide    decision JSON
#   hardware-tier.sh detect    shell assignments
#
# Mocked probe (same names as qwen4.sh, plus gfx and RAM):
#   TIER_MOCK=1 or QWEN4_MOCK=1
#   QWEN4_MOCK_GPUS / TIER_MOCK_GPUS
#   QWEN4_MOCK_RAM_GIB / TIER_MOCK_RAM_GB
#   QWEN4_MOCK_AMD_IGPU=1
#   TIER_MOCK_GFX=gfx1103
#   AMD_IGPU_MODE=1
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PY="$SCRIPT_DIR/hardware_tier.py"
PROFILES="$SCRIPT_DIR/glimmer-profiles.json"

need_py() { command -v python3 >/dev/null 2>&1 || { echo "python3 is required" >&2; exit 1; }; }
need_jq() { command -v jq >/dev/null 2>&1 || { echo "jq is required" >&2; exit 1; }; }

trim() {
    local s="$1"
    s="${s#"${s%%[![:space:]]*}"}"
    s="${s%"${s##*[![:space:]]}"}"
    printf '%s' "$s"
}

probe_gpus_from_lines() {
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
                '$g + [{name:$n, vram_mib:$m, compute_cap:$c, vendor:"NVIDIA"}]')"
        else
            gpus="$(jq -n --argjson g "$gpus" --arg n "$name" --argjson m "$mem" \
                '$g + [{name:$n, vram_mib:$m, vendor:"NVIDIA"}]')"
        fi
    done
    printf '%s' "$gpus"
}

# KFD node properties: an explicit gfxNNNN token if present, else decode the
# decimal gfx_target_version (major*10000 + minor*100 + stepping; minor and
# stepping are printed in hex, e.g. 110003 -> gfx1103, 90010 -> gfx90a,
# 100300 -> gfx1030). CPU nodes report 0 and are skipped.
KFD_NODES="${TIER_KFD_NODES:-/sys/class/kfd/kfd/topology/nodes}"
kfd_gfx() {
    local f v
    v="$(grep -h -o -E '\bgfx[0-9a-f]+\b' "$KFD_NODES"/*/properties 2>/dev/null | head -1 || true)"
    if [[ -n "$v" ]]; then printf '%s' "$v"; return; fi
    for f in "$KFD_NODES"/*/properties; do
        [[ -r "$f" ]] || continue
        v="$(awk '$1=="gfx_target_version" && $2+0>0 {print $2+0; exit}' "$f" 2>/dev/null || true)"
        if [[ -n "$v" ]]; then
            printf 'gfx%d%x%x' "$((v / 10000))" "$(((v / 100) % 100))" "$((v % 100))"
            return
        fi
    done
}

detect_gfx() {
    if [[ -n "${TIER_MOCK_GFX:-}" ]]; then
        printf '%s' "$TIER_MOCK_GFX"
        return
    fi
    if [[ "${QWEN4_MOCK:-0}" == "1" || "${TIER_MOCK:-0}" == "1" ]]; then
        if [[ "${QWEN4_MOCK_AMD_IGPU:-0}" == "1" || "${TIER_MOCK_AMD_IGPU:-0}" == "1" ]]; then
            printf '%s' "gfx1103"
        fi
        return
    fi
    local gfx=""
    if command -v rocminfo >/dev/null 2>&1; then
        gfx="$(rocminfo 2>/dev/null | awk '/Name: *gfx/{print $2; exit}')"
    fi
    if [[ -z "$gfx" && -d "$KFD_NODES" ]]; then
        gfx="$(kfd_gfx)"
    fi
    # Only a real target such as gfx1103 counts; never the bare key name "gfx".
    [[ "$gfx" =~ ^gfx[0-9a-f]+$ ]] || gfx=""
    printf '%s' "$gfx"
}

cmd_probe() {
    need_jq
    local gpus cuda ram amd=false vk=false gfx=""
    [[ "${AMD_IGPU_MODE:-0}" == "1" ]] && vk=true
    if [[ "${QWEN4_MOCK:-0}" == "1" || "${TIER_MOCK:-0}" == "1" ]]; then
        [[ "${QWEN4_MOCK_AMD_IGPU:-0}" == "1" || "${TIER_MOCK_AMD_IGPU:-0}" == "1" ]] && amd=true
        gpus="$(printf '%s\n' "${TIER_MOCK_GPUS:-${QWEN4_MOCK_GPUS:-}}" | probe_gpus_from_lines)"
        ram="${TIER_MOCK_RAM_GB:-${QWEN4_MOCK_RAM_GIB:-0}}"
        cuda="${QWEN4_MOCK_CUDA:-}"
        gfx="$(detect_gfx)"
    else
        local query=""
        if command -v nvidia-smi >/dev/null 2>&1; then
            query="$(nvidia-smi --query-gpu=name,memory.total,compute_cap --format=csv,noheader,nounits 2>/dev/null || true)"
            cuda="$(nvidia-smi 2>/dev/null | sed -n 's/.*CUDA Version: *\([0-9.][0-9.]*\).*/\1/p' | head -1 || true)"
        fi
        gpus="$(printf '%s\n' "$query" | probe_gpus_from_lines)"
        ram=0
        if [[ -r /proc/meminfo ]]; then
            local kib
            kib="$(awk '/^MemTotal:/{print $2; exit}' /proc/meminfo)"
            [[ "$kib" =~ ^[0-9]+$ ]] && ram=$((kib / 1024 / 1024))
        fi
        if grep -m1 '^model name' /proc/cpuinfo 2>/dev/null | grep -qi '7940HS' \
            && { lspci 2>/dev/null | grep -qi 'radeon\|amdgpu' || lsmod 2>/dev/null | grep -q '^amdgpu '; }; then
            amd=true
        fi
        gfx="$(detect_gfx)"
    fi
    [[ "$ram" =~ ^[0-9]+([.][0-9]+)?$ ]] || ram=0
    local amd_json vk_json gfx_json
    amd_json=$amd
    vk_json=$vk
    if [[ -n "$gfx" ]]; then gfx_json="$(jq -n --arg g "$gfx" '$g')"; else gfx_json=null; fi
    jq -n \
        --argjson gpus "$gpus" \
        --argjson ram "$ram" \
        --argjson amd "$amd_json" \
        --argjson vk "$vk_json" \
        --argjson gfx "$gfx_json" \
        --arg cuda "${cuda:-}" \
        '{gpus:$gpus, ram_gib:$ram, system_ram_gb:$ram, amd_igpu:$amd, is_apu:$amd, amd_igpu_mode:$vk, gfx:$gfx, cuda:(if $cuda=="" then null else $cuda end)}'
}

cmd_decide() {
    need_py
    cmd_probe | python3 "$PY" --profiles "$PROFILES" "$@"
}

cmd_detect() { cmd_decide --shell; }

case "${1:-help}" in
    probe)  shift; cmd_probe "$@" ;;
    decide) shift; cmd_decide "$@" ;;
    detect) shift; cmd_detect "$@" ;;
    help|--help|-h|*) sed -n '2,16p' "$0" | sed 's/^# \?//' ;;
esac
