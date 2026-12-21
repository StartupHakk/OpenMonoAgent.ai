#!/usr/bin/env bash
# Hardware-tier detector: one case per routing rule, plus the Section 5.3 edges.
# Mocked probes only. No GPU, no network.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

route_of() {
    env TIER_MOCK=1 QWEN4_MOCK=1 "$@" bash "$REPO/scripts/hardware-tier.sh" decide 2>/dev/null | jq -r '.route'
}
expect() { # label want env...
    local label="$1" want="$2"; shift 2
    local got; got="$(route_of "$@")"
    [[ "$got" == "$want" ]] && ok "$label -> $want" || bad "$label: got $got, want $want"
}

# Rule 1: dual Volta 64 GB.
expect "dual V100S" GLIMMER_VOLTA_SM70 \
    TIER_MOCK_GPUS=$'Tesla V100S,32768,7.0\nTesla V100S,32768,7.0' TIER_MOCK_RAM_GB=64

# Rule 1 edge: single Volta falls through.
expect "single V100S" FALLBACK \
    TIER_MOCK_GPUS="Tesla V100S,32768,7.0" TIER_MOCK_RAM_GB=64

# Rule 2: 24 GB Ampere SM86.
expect "3090 Ti 24 GB" GLIMMER_24GB \
    TIER_MOCK_GPUS="NVIDIA GeForce RTX 3090 Ti,24576,8.6" TIER_MOCK_RAM_GB=64

# Rule 2 edge: 24 GB Ada is expected, unverified, still Glimmer.
got="$(TIER_MOCK=1 TIER_MOCK_GPUS="NVIDIA GeForce RTX 4090,24576,8.9" TIER_MOCK_RAM_GB=64 bash "$REPO/scripts/hardware-tier.sh" decide 2>/dev/null)"
[[ "$(jq -r '.route' <<<"$got")" == "GLIMMER_24GB" ]] && ok "24 GB Ada -> GLIMMER_24GB" || bad "24 GB Ada: $(jq -r .route <<<"$got")"
[[ "$(jq -r '.measured' <<<"$got")" == "expected, unverified" ]] && ok "24 GB Ada marked expected, unverified" || bad "Ada measured: $(jq -r .measured <<<"$got")"

# Rule 3: 7940HS 32 GB brick.
expect "7940HS 32 GB" GLIMMER_APU_VULKAN \
    TIER_MOCK_GPUS="" TIER_MOCK_AMD_IGPU=1 TIER_MOCK_GFX=gfx1103 TIER_MOCK_RAM_GB=32 AMD_IGPU_MODE=1

# Reported 30 GiB is the 32 GB class floor used by the repo.
expect "7940HS reports 30 GiB" GLIMMER_APU_VULKAN \
    TIER_MOCK_GPUS="" QWEN4_MOCK_AMD_IGPU=1 TIER_MOCK_GFX=gfx1103 QWEN4_MOCK_RAM_GIB=30 AMD_IGPU_MODE=1

# Rule 4: 8, 12, 16 GB NVIDIA.
expect "RTX 3070 8 GB" QWEN4_MOE_STRATA \
    TIER_MOCK_GPUS="NVIDIA GeForce RTX 3070,8192,8.6" TIER_MOCK_RAM_GB=32
expect "12 GB NVIDIA" QWEN4_MOE_STRATA \
    TIER_MOCK_GPUS="NVIDIA GeForce RTX 3060,12288,8.6" TIER_MOCK_RAM_GB=32
expect "16 GB NVIDIA" QWEN4_MOE_STRATA \
    TIER_MOCK_GPUS="NVIDIA GeForce RTX 4080,16384,8.9" TIER_MOCK_RAM_GB=32

got="$(TIER_MOCK=1 TIER_MOCK_GPUS="NVIDIA GeForce RTX 3060,12288,8.6" TIER_MOCK_RAM_GB=32 bash "$REPO/scripts/hardware-tier.sh" decide 2>/dev/null)"
[[ "$(jq -r '.measured' <<<"$got")" == "inherited from 8 GB, unverified" ]] && ok "12 GB marked inherited" || bad "12 GB measured: $(jq -r .measured <<<"$got")"

# Fallback: CPU only.
expect "CPU only" FALLBACK TIER_MOCK_GPUS="" TIER_MOCK_RAM_GB=32

# Volta guard: muse-inference refused below SM80.
allowed="$(TIER_MOCK=1 TIER_MOCK_GPUS=$'Tesla V100S,32768,7.0\nTesla V100S,32768,7.0' TIER_MOCK_RAM_GB=64 bash "$REPO/scripts/hardware-tier.sh" decide 2>/dev/null | jq -r '.muse_inference_allowed')"
[[ "$allowed" == "false" ]] && ok "Volta refuses muse-inference" || bad "Volta muse-inference allowed=$allowed"

# ROCm guard: CWSR 1 and MES 139 refuses.
if GLIMMER_MOCK_CWSR=1 GLIMMER_MOCK_MES=139 bash "$REPO/scripts/glimmer.sh" rocm-guard >/tmp/glimmer-rocm.out 2>/tmp/glimmer-rocm.err; then
    bad "ROCm guard accepted cwsr_enable=1 with MES 139"
else
    grep -q "cwsr_enable" /tmp/glimmer-rocm.err && ok "ROCm guard refuses CWSR 1 and MES below 150" || bad "ROCm guard message: $(cat /tmp/glimmer-rocm.err)"
fi
GLIMMER_MOCK_CWSR=0 GLIMMER_MOCK_MES=139 bash "$REPO/scripts/glimmer.sh" rocm-guard >/dev/null 2>&1 \
    && ok "ROCm guard accepts cwsr_enable=0" || bad "ROCm guard refused cwsr_enable=0"

# Brick launcher prints the Glimmer Vulkan recipe, not Qwen4.
T="$(mktemp -d)"
mkdir -p "$T/models"
touch "$T/models/Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf" "$T/models/dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf"
printf '#!/bin/sh\nexit 0\n' > "$T/llama-server"; chmod +x "$T/llama-server"
out="$(OPENMONO_STATE_DIR="$T/state" OPENMONO_MODELS_DIR="$T/models" GLIMMER_LLAMA_BINARY="$T/llama-server" bash "$REPO/scripts/qwen4-brick.sh" print-cmd 2>&1)"
for want in "Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf" "dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf" "--spec-type draft-dflash2" "--spec-draft-n-max 7" "-c 32768" "-fa on" "--reasoning-effort medium" "GGML_VK_ALLOW_GRAPHICS_QUEUE=1"; do
    grep -q -- "$want" <<<"$out" && ok "brick command has: $want" || bad "brick command lacks: $want ($out)"
done
grep -q "Qwen4" <<<"$out" && bad "brick command still names Qwen4" || ok "brick command does not name Qwen4"
rm -rf "$T"

echo "$pass passed, $fail failed"
[[ "$fail" -eq 0 ]]
