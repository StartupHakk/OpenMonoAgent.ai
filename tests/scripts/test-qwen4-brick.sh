#!/usr/bin/env bash
# scripts/qwen4-brick.sh (legacy, manual only): the 7940hs-vulkan source build's llama-server command.
# Loopback by default, a non-loopback bind needs a key, and the key reaches
# llama-server only as --api-key-file (never inline). Self-contained: the
# binary is a stub that records its argv.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
export OPENMONO_STATE_DIR="$T/state" OPENMONO_MODELS_DIR="$T/models" QWEN4_LLAMA_BINARY="$T/llama-server"
mkdir -p "$T/models" "$T/state"
touch "$T/models/Qwen4-35B-A3B-UD-Q4_K_XL-00001-of-00002.gguf"
printf '#!/bin/sh\nexit 0\n' > "$T/llama-server"; chmod +x "$T/llama-server"
BRICK="$REPO/scripts/qwen4-brick.sh"
unset STRATA_HOST QWEN4_API_KEY_FILE

out="$(bash "$BRICK" print-cmd 2>&1)"
for want in "--host 127.0.0.1" "--port 7474" "-c 65536" "-np 1" "--spec-type draft-mtp" "--spec-draft-n-max 1" \
            "--cache-type-k f16" "--cache-type-v f16" "-fa on" "--reasoning off" "per_layer_token_embd=CPU" "--no-mmproj"; do
    grep -q -- "$want" <<<"$out" && ok "default command has: $want" || bad "default command lacks: $want ($out)"
done
grep -q -- "--api-key" <<<"$out" && bad "no key configured but --api-key present" || ok "no key flag without a key"

out="$(STRATA_HOST=0.0.0.0 bash "$BRICK" print-cmd 2>&1)"; rc=$?
[[ $rc -ne 0 ]] && ok "0.0.0.0 without a key is refused" || bad "0.0.0.0 without a key was accepted: $out"

echo "sk-test-key-123" > "$T/key"; chmod 600 "$T/key"
out="$(STRATA_HOST=0.0.0.0 QWEN4_API_KEY_FILE="$T/key" bash "$BRICK" print-cmd 2>&1)"
grep -q -- "--host 0.0.0.0" <<<"$out" && ok "STRATA_HOST=0.0.0.0 binds the LAN with a key" || bad "LAN bind missing: $out"
grep -q -- "--api-key-file $T/key" <<<"$out" && ok "key passed as --api-key-file" || bad "no --api-key-file: $out"
grep -q "sk-test-key-123" <<<"$out" && bad "key value printed" || ok "key value never printed"

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
