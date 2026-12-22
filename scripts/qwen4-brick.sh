#!/usr/bin/env bash
# OpenMonoAgent.ai: Ryzen 9 7940HS brick (Radeon 780M, 32 GB RAM).
# Default model is Muse Glimmer 1.5 30B UD-Q4_K_XL plus the DFlash-2 Q4_K_M
# drafter on llama.cpp Vulkan RADV, draft depth 7, 32K context, flash attention
# on, reasoning effort medium.
#
# This script is the brick launcher. It delegates to scripts/glimmer.sh with
# the 7940hs-vulkan profile. The previous Qwen4 brick recipe is no longer the
# default.
#
#   qwen4-brick.sh fetch       download Glimmer weights and the DFlash-2 drafter
#   qwen4-brick.sh build       build llama-server at the pinned llama.cpp commit with Vulkan
#   qwen4-brick.sh print-cmd   print the llama-server command (key file path only)
#   qwen4-brick.sh serve       start llama-server in the background (--foreground for a unit)
#   qwen4-brick.sh stop|status|logs
#   qwen4-brick.sh rocm-guard  refuse muse-inference ROCm when CWSR is on and MES is below 150
#
# Environment:
#   STRATA_HOST=0.0.0.0     LAN access (default 127.0.0.1). A non-loopback bind needs a key.
#   GLIMMER_API_KEY_FILE    file holding the bearer key (0600). The key never goes on the command line.
#   INFERENCE_PORT          default 7474
#   OPENMONO_MODELS_DIR     models folder (default <repo>/models)
#   OPENMONO_REASONING_EFFORT=low   latency override on the brick (default medium)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export TIER_MOCK_AMD_IGPU="${TIER_MOCK_AMD_IGPU:-${QWEN4_MOCK_AMD_IGPU:-1}}"
export QWEN4_MOCK_AMD_IGPU="${QWEN4_MOCK_AMD_IGPU:-1}"
export AMD_IGPU_MODE="${AMD_IGPU_MODE:-1}"
export TIER_MOCK_GFX="${TIER_MOCK_GFX:-gfx1103}"
if [[ -z "${QWEN4_MOCK_RAM_GIB:-}" && -z "${TIER_MOCK_RAM_GB:-}" ]]; then
    export QWEN4_MOCK_RAM_GIB=30
fi
if [[ -n "${QWEN4_LLAMA_BINARY:-}" && -z "${GLIMMER_LLAMA_BINARY:-}" ]]; then
    export GLIMMER_LLAMA_BINARY="$QWEN4_LLAMA_BINARY"
fi

# Force the brick profile even when this helper is invoked off the brick, so
# print-cmd and tests still emit the Glimmer Vulkan recipe.
if [[ -z "${GLIMMER_DECISION_FILE:-}" ]]; then
    tmp="$(mktemp "${TMPDIR:-/tmp}/glimmer-brick.XXXXXX")"
    python3 - "$SCRIPT_DIR/glimmer-profiles.json" > "$tmp" <<'PY'
import json, sys
table = json.load(open(sys.argv[1], encoding="utf-8"))
profile = next(p for p in table["profiles"] if p["id"] == "7940hs-vulkan")
json.dump({
    "route": "GLIMMER_APU_VULKAN",
    "profile_id": "7940hs-vulkan",
    "use_glimmer": True,
    "muse_inference_allowed": True,
    "profile": profile,
    "model_name": table["model_name"],
    "server": profile["server"],
    "client": profile["client"],
}, sys.stdout)
PY
    export GLIMMER_DECISION_FILE="$tmp"
    trap 'rm -f "$tmp"' EXIT
fi

bash "$SCRIPT_DIR/glimmer.sh" "$@"
