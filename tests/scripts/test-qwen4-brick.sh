#!/usr/bin/env bash
# scripts/qwen4-brick.sh: Ryzen 9 7940HS brick with 32 GB RAM.
# Default recipe is Muse Glimmer 1.5 30B plus DFlash-2 on llama.cpp Vulkan.
# Loopback by default, a non-loopback bind needs a key, and the key reaches
# llama-server only as --api-key-file (never inline).
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
export OPENMONO_STATE_DIR="$T/state" OPENMONO_MODELS_DIR="$T/models" GLIMMER_LLAMA_BINARY="$T/llama-server"
mkdir -p "$T/models" "$T/state"
touch "$T/models/Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf" "$T/models/dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf"
printf '#!/bin/sh\nexit 0\n' > "$T/llama-server"; chmod +x "$T/llama-server"
BRICK="$REPO/scripts/qwen4-brick.sh"
unset STRATA_HOST QWEN4_API_KEY_FILE GLIMMER_API_KEY_FILE OPENMONO_REASONING_EFFORT

out="$(bash "$BRICK" print-cmd 2>&1)"
for want in "--host 127.0.0.1" "--port 7474" "-c 32768" "-np 1" "--spec-type draft-dflash2" "--spec-draft-n-max 7" \
            "-fa on" "--jinja" "--reasoning-effort medium" "Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf" \
            "dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf" "GGML_VK_ALLOW_GRAPHICS_QUEUE=1"; do
    grep -q -- "$want" <<<"$out" && ok "default command has: $want" || bad "default command lacks: $want ($out)"
done
grep -q "Qwen4" <<<"$out" && bad "brick command still names Qwen4" || ok "brick command does not name Qwen4"
grep -q -- "--api-key" <<<"$out" && bad "no key configured but --api-key present" || ok "no key flag without a key"

out="$(OPENMONO_REASONING_EFFORT=low bash "$BRICK" print-cmd 2>&1)"
grep -q -- "--reasoning-effort low" <<<"$out" && ok "brick effort override low" || bad "effort override missing: $out"

out="$(STRATA_HOST=0.0.0.0 bash "$BRICK" print-cmd 2>&1)"; rc=$?
[[ $rc -ne 0 ]] && ok "0.0.0.0 without a key is refused" || bad "0.0.0.0 without a key was accepted: $out"

echo "sk-test-key-123" > "$T/key"; chmod 600 "$T/key"
out="$(STRATA_HOST=0.0.0.0 QWEN4_API_KEY_FILE="$T/key" bash "$BRICK" print-cmd 2>&1)"
grep -q -- "--host 0.0.0.0" <<<"$out" && ok "STRATA_HOST=0.0.0.0 binds the LAN with a key" || bad "LAN bind missing: $out"
grep -q -- "--api-key-file $T/key" <<<"$out" && ok "key passed as --api-key-file" || bad "no --api-key-file: $out"
grep -q "sk-test-key-123" <<<"$out" && bad "key value printed" || ok "key value never printed"

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
