#!/usr/bin/env bash
# Tests for scripts/lib/llama-compose.sh — the shared generator behind the
# llama-server compose fragments that install.sh writes to
# docker/docker-compose.override.yml (CUDA / Vulkan / CPU variants), plus the
# base docker/docker-compose.yml command block.
#
# Runs the generator directly (no installer, no docker, no docker compose):
# the emitted compose *source* is asserted textually, and — when python3 has
# PyYAML — a synthetic full override is validated structurally.
# Self-contained: uses only mktemp dirs; touches no real state.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"

pass=0
fail=0
ok()   { echo "ok   - $*"; pass=$((pass + 1)); }
bad()  { echo "FAIL - $*"; fail=$((fail + 1)); }

# check_eq <desc> <want> <got>
check_eq() {
    if [[ "$2" == "$3" ]]; then ok "$1"; else bad "$1 (want '$2', got '$3')"; fi
}

# count_occurrences <file> <fixed-string>
count_occurrences() {
    grep -c -- "$2" "$1" 2>/dev/null || true
}

if ! source "$REPO_DIR/scripts/lib/llama-compose.sh"; then
    echo "FAIL - cannot source scripts/lib/llama-compose.sh"
    exit 1
fi

T="$(mktemp -d)"
trap 'rm -rf "$T"' EXIT

# ── Generate one full override per variant (mirrors install.sh's heredoc) ────
gen_override() { # <out> <variant> <image> <ctx> <extra-service-lines...>
    local out="$1" variant="$2" image="$3" ctx="$4"; shift 4
    {
        echo "services:"
        echo "  llama-server:"
        echo "    image: \${LLAMA_IMAGE:-$image}"
        for line in "$@"; do echo "$line"; done
        echo "    command: >"
        om_llama_command_lines "$variant" "$ctx" q8_0 q8_0 14
        echo "    environment:"
        om_llama_api_key_env_lines
    } > "$out"
}

gen_override "$T/cuda.yml"    cuda    "example.test/server-cuda:test" 196608 \
    "    deploy:" \
    "      resources:" \
    "        reservations:" \
    "          devices:" \
    "            - driver: nvidia" \
    "              count: 1" \
    "              capabilities: [gpu]"
gen_override "$T/vulkan.yml"  vulkan  "example.test/server-vulkan:test" 196608 \
    "    devices:" \
    "      - /dev/dri:/dev/dri" \
    "    shm_size: \"4gb\""
gen_override "$T/cpu.yml"     cpu     "example.test/server:test" 65536

for f in cuda vulkan cpu; do
    [[ -s "$T/$f.yml" ]] && ok "generated $f override" || bad "generated $f override (empty)"
done
# One slot unless docker/.env says otherwise (the iGPU Qwen4 row and the other defaults run -np 1).
for f in cuda vulkan cpu; do
    check_eq "$f: --parallel defaults to 1 slot" "1" "$(grep -cF -- '--parallel ${INFERENCE_PARALLEL:-1}' "$T/$f.yml")"
done

# ── (i) No --api-key anywhere in generated output ─────────────────────────────
# (--api-key-file, which takes only a path, is fine; ARGV_KEY matches the key flag.)
ARGV_KEY='--api-key([[:space:]}]|$)'
for f in cuda vulkan cpu; do
    if grep -qE -- "$ARGV_KEY" "$T/$f.yml"; then
        bad "$f: no --api-key anywhere in generated output"
    else
        ok "$f: no --api-key anywhere in generated output"
    fi
done
# The base compose file too.
BASE="$REPO_DIR/docker/docker-compose.yml"
if grep -qE -- "$ARGV_KEY" "$BASE"; then
    bad "base docker-compose.yml: no --api-key anywhere"
else
    ok "base docker-compose.yml: no --api-key anywhere"
fi
# ...and install.sh itself, outside comments (the only live emission path is
# the lib; install.sh must not bake the flag any more).
if grep -nE -- "$ARGV_KEY" "$REPO_DIR/scripts/install.sh" | grep -vq '^\s*[0-9]*:#'; then
    bad "install.sh: no --api-key flag outside comments"
else
    ok "install.sh: no --api-key flag outside comments"
fi

# ── (ii) The key comes from the key file, never the container environment ───
for f in cuda vulkan cpu; do
    n="$(count_occurrences "$T/$f.yml" 'LLAMA_ARG_API_KEY_FILE=/run/secrets/llama_api_key')"
    check_eq "$f: key-file env entry exactly once" "1" "$n"
    check_eq "$f: no LLAMA_API_KEY env entry" "0" "$(count_occurrences "$T/$f.yml" 'LLAMA_API_KEY=')"
done
check_eq "base compose: no LLAMA_API_KEY in any environment" "0" \
    "$(grep -cE '^[[:space:]]*-[[:space:]]*LLAMA_API_KEY=' "$BASE" || true)"
svc_block() { awk -v s="  $2:" 'f && /^  [a-z][a-z-]*:/ { exit } $0 == s { f = 1 } f' "$1"; }
svc_block "$BASE" llama-server | grep -q 'LLAMA_ARG_API_KEY_FILE=/run/secrets/llama_api_key' \
    && ok "base compose: llama-server reads the key file" || bad "base compose: llama-server reads the key file"
for svc in llama-server caddy llama-key-check; do
    svc_block "$BASE" "$svc" | grep -qE '^      - llama_api_key$' \
        && ok "base compose: $svc mounts the llama_api_key secret" \
        || bad "base compose: $svc mounts the llama_api_key secret"
done
for svc in llama-server caddy; do
    svc_block "$BASE" "$svc" | grep -A2 'depends_on:' | grep -q 'llama-key-check:' \
        && ok "base compose: $svc waits for llama-key-check" \
        || bad "base compose: $svc waits for llama-key-check"
done
grep -qE '^secrets:' "$BASE" && grep -q 'file: ${OPENMONO_INFERENCE_KEY_FILE:-./.llama-api-key}' "$BASE" \
    && ok "base compose: llama_api_key secret is the 0600 key file beside docker/.env" \
    || bad "base compose: llama_api_key secret is the 0600 key file beside docker/.env"
CADDY="$REPO_DIR/docker/Caddyfile"
check_eq "Caddyfile: no {\$LLAMA_API_KEY} placeholder" "0" "$(count_occurrences "$CADDY" '{$LLAMA_API_KEY}')"
check_eq "Caddyfile: bearer read from the secret file on both routes" "2" \
    "$(count_occurrences "$CADDY" 'Bearer {file./run/secrets/llama_api_key}')"

# ── (iii) Each optional knob appears exactly once as a ${VAR:+...} line ──────
declare -A KNB=(
    [LLAMA_SPEC_TYPE]='--spec-type'
    [LLAMA_CACHE_RAM]='--cache-ram'
    [LLAMA_CTX_CHECKPOINTS]='--ctx-checkpoints'
    [LLAMA_CHECKPOINT_MIN_STEP]='--checkpoint-min-step'
    [LLAMA_KV_UNIFIED]='--kv-unified'
    [LLAMA_MMPROJ_OFFLOAD]='--no-mmproj-offload'
    [LLAMA_EXTRA_ARGS]=''
)
for f in cuda vulkan cpu; do
    for k in "${!KNB[@]}"; do
        n="$(grep -cE "\\\$\{$k:\\+\S" "$T/$f.yml" || true)"
        # LLAMA_EXTRA_ARGS has no "${VAR:+...}" wrapper (appended verbatim).
        if [[ "$k" == "LLAMA_EXTRA_ARGS" ]]; then
            n="$(count_occurrences "$T/$f.yml" '${LLAMA_EXTRA_ARGS}')"
        fi
        check_eq "$f: \${$k:+...} exactly once" "1" "$n"
    done
    # Recommended values documented, old draft flags never emitted.
    grep -q -- '--draft' "$T/$f.yml" && bad "$f: no --draft/--draft-max flags" \
        || ok "$f: no --draft/--draft-max flags"
done
for d in docker/.env.example scripts/lib/llama-compose.sh; do
    grep -q 'ngram-mod' "$REPO_DIR/$d" && ok "$d documents ngram-mod" \
        || bad "$d documents ngram-mod"
    grep -q 'b11723' "$REPO_DIR/$d" && ok "$d documents the b11723 build floor" \
        || bad "$d documents the b11723 build floor"
done
grep -q '^#LLAMA_SPEC_TYPE=ngram-mod' "$REPO_DIR/docker/.env.example" \
    && ok ".env.example has commented LLAMA_SPEC_TYPE=ngram-mod" \
    || bad ".env.example has commented LLAMA_SPEC_TYPE=ngram-mod"
grep -q '^#LLAMA_CACHE_RAM=16384' "$REPO_DIR/docker/.env.example" \
    && ok ".env.example has commented LLAMA_CACHE_RAM=16384" \
    || bad ".env.example has commented LLAMA_CACHE_RAM=16384"
grep -q '^#LLAMA_CHECKPOINT_MIN_STEP=4096' "$REPO_DIR/docker/.env.example" \
    && ok ".env.example has commented LLAMA_CHECKPOINT_MIN_STEP=4096" \
    || bad ".env.example has commented LLAMA_CHECKPOINT_MIN_STEP=4096"

# ── (iv) mmproj line unchanged (byte-identical to the pre-refactor text) ─────
want_mmproj='      --metrics ${MODEL_MMPROJ:+--mmproj /models/${MODEL_MMPROJ} --image-min-tokens 1024 --image-max-tokens 1280}'
for f in cuda vulkan cpu; do
    check_eq "$f: mmproj/metrics line unchanged" "1" "$(count_occurrences "$T/$f.yml" "$want_mmproj")"
done
# Base compose never had the interpolation form (it hardcodes no mmproj).
check_eq "base compose: mmproj interpolation block untouched" "0" \
    "$(count_occurrences "$BASE" 'MODEL_MMPROJ:+--mmproj')"

# ── (v) Variant equality outside the variant-specific parts ──────────────────
# Drop every variant- or host-specific line (service options, env entries,
# and the command lines install.sh parameterizes per variant/host), then
# compare the remainder as a sorted set — what is left must be byte-identical
# across CUDA / Vulkan / CPU, which is exactly the shared-lib guarantee.
norm() {
    grep -vE 'image:|deploy:|resources:|reservations:|driver:|count:|capabilities:|devices:|shm_size|group_add|/dev/dri|GGML_VULKAN_DEVICE|RADV_PERFTEST|LLAMA_ARG_API_KEY_FILE|command: >|environment:|^\s*$' "$1" |
        grep -vE -- '--threads|--threads-batch|--n-gpu-layers|-ngl |--no-mmap|--cache-type-k|--cache-type-v|--ctx-size \$\{CTX_SIZE:-|--batch-size|--ubatch-size' |
        sort
}
norm "$T/cuda.yml"   > "$T/cuda.norm"
norm "$T/vulkan.yml" > "$T/vulkan.norm"
norm "$T/cpu.yml"    > "$T/cpu.norm"
check_eq "cuda vs vulkan: identical outside variant-specific parts" \
    "0" "$(comm -3 "$T/cuda.norm" "$T/vulkan.norm" | wc -l | tr -d ' ')"
check_eq "cuda vs cpu: identical outside variant-specific parts" \
    "0" "$(comm -3 "$T/cuda.norm" "$T/cpu.norm" | wc -l | tr -d ' ')"

# ── (vi) Unknown variant is rejected ──────────────────────────────────────────
if om_llama_command_lines bogus 1234 >/dev/null 2>&1; then
    bad "unknown variant rejected"
else
    ok "unknown variant rejected"
fi

# ── (vii) Structural YAML validation (python3 + PyYAML when available) ───────
if command -v python3 >/dev/null 2>&1 && python3 -c 'import yaml' 2>/dev/null; then
    # The command: > block contains literal ${...} compose placeholders, which
    # is valid YAML (plain scalars), so files parse as-is.
    for f in "$BASE" "$T/cuda.yml" "$T/vulkan.yml" "$T/cpu.yml"; do
        if python3 - "$f" <<'PYEOF'
import sys, yaml
with open(sys.argv[1]) as fh:
    doc = yaml.safe_load(fh)
svc = doc["services"]["llama-server"]
cmd = svc.get("command", "")
import re
assert not re.search(r"--api-key(\s|}|$)", cmd), "api key must not be in command"
if "environment" in svc:
    env = svc["environment"]
    entries = [f"{k}={v}" for k, v in env.items()] if isinstance(env, dict) else env
    assert not any(str(e).startswith("LLAMA_API_KEY=") for e in entries), "key must not be in the environment"
    assert any(str(e).startswith("LLAMA_ARG_API_KEY_FILE=") for e in entries), "key-file entry missing"
PYEOF
        then ok "YAML parses + llama-server shape valid: $(basename "$f")"
        else bad "YAML parses + llama-server shape valid: $(basename "$f")"
        fi
    done
else
    echo "skip - python3/PyYAML not present (skipping structural YAML validation)"
fi

# ── (viii) om_llama_repair_legacy_api_key repairs old overrides ─────────────
# Synthetic legacy overrides: the key baked into the command as --api-key, or
# passed as a LLAMA_API_KEY environment entry (the previous wiring). Asserts:
# no argv key and no LLAMA_API_KEY entry remain, exactly one key-file entry,
# the repair is silent (no awk escape warnings) and a second run is a no-op.
repair_legacy_case() { # <name> <env-block: none|other|key>
    local name="$1" env="$2" file err n
    file="$T/legacy-$name.yml"
    {
        printf 'services:\n  llama-server:\n    image: example.test/server-cuda:test\n'
        case "$env" in
            other) printf '    environment:\n      - GLIBC_TUNABLES=glibc.malloc.tcache_count=0\n' ;;
            key)   printf '    environment:\n      - LLAMA_API_KEY=${LLAMA_API_KEY:-}\n      - NVIDIA_VISIBLE_DEVICES=all\n' ;;
        esac
        printf '    command: >\n'
        printf '      - --model /models/model.gguf\n'
        [[ "$env" == "key" ]] || printf '      - ${LLAMA_API_KEY:+--api-key ${LLAMA_API_KEY}}\n'
        [[ "$env" != "none" ]] || printf '    volumes:\n      - ./models:/models:ro\n'
    } > "$file"

    om_llama_override_needs_key_repair "$file" && ok "repair($name): detected as needing repair" \
        || bad "repair($name): detected as needing repair"

    err="$(om_llama_repair_legacy_api_key "$file" 2>&1 >/dev/null)" || true
    if [[ -n "$err" ]]; then
        bad "repair($name): silent (no stderr output: $err)"
    else
        ok "repair($name): silent (no stderr output)"
    fi

    grep -qE -- "$ARGV_KEY" "$file" && bad "repair($name): --api-key line stripped" \
        || ok "repair($name): --api-key line stripped"
    check_eq "repair($name): no LLAMA_API_KEY env entry" "0" "$(grep -c 'LLAMA_API_KEY=' "$file" || true)"
    n="$(grep -c '^      - LLAMA_ARG_API_KEY_FILE=/run/secrets/llama_api_key$' "$file" || true)"
    check_eq "repair($name): key-file entry exactly once" "1" "$n"
    grep -q -- '--model /models/model.gguf' "$file" && ok "repair($name): command kept" \
        || bad "repair($name): command kept"
    [[ "$env" != "key" ]] || { grep -q 'NVIDIA_VISIBLE_DEVICES=all' "$file" && ok "repair($name): other env kept" \
        || bad "repair($name): other env kept"; }

    om_llama_override_needs_key_repair "$file" && bad "repair($name): no longer needs repair" \
        || ok "repair($name): no longer needs repair"
    om_llama_repair_legacy_api_key "$file"
    n="$(grep -c '^      - LLAMA_ARG_API_KEY_FILE=/run/secrets/llama_api_key$' "$file" || true)"
    check_eq "repair($name): idempotent" "1" "$n"
}
repair_legacy_case "no-env" none
repair_legacy_case "with-env" other
repair_legacy_case "env-key" key
om_llama_override_needs_key_repair "$T/does-not-exist.yml" && bad "repair: a missing override needs nothing" \
    || ok "repair: a missing override needs nothing"

# ── (ix) Build gating: flags the image build does not support are omitted ───
GATED=(--spec-type --cache-ram --ctx-checkpoints --checkpoint-min-step --kv-unified)

# Stock image new enough: every gated knob line emitted, output identical to
# the ungated (no image) form, no warnings.
om_llama_command_lines cuda 196608 q8_0 q8_0 14 > "$T/ungated.txt" 2>/dev/null
om_llama_command_lines cuda 196608 q8_0 q8_0 14 "ghcr.io/ggml-org/llama.cpp:server-cuda-b12110" \
    > "$T/stock.txt" 2> "$T/stock.err"
check_eq "stock b12110: output identical to ungated" "" "$(diff "$T/ungated.txt" "$T/stock.txt")"
check_eq "stock b12110: no warnings" "" "$(cat "$T/stock.err")"
for flag in "${GATED[@]}"; do
    check_eq "stock b12110: $flag emitted" "1" "$(count_occurrences "$T/stock.txt" ":+$flag")"
done
check_eq "image build parsed from stock tag" "12110" "$(om_llama_image_build ghcr.io/ggml-org/llama.cpp:server-vulkan-b12110)"

# Stock image between floors: --spec-type (b11723) skipped, the rest kept.
om_llama_command_lines cpu 65536 q8_0 q8_0 8 "ghcr.io/ggml-org/llama.cpp:server-b11000" \
    > "$T/mid.txt" 2> "$T/mid.err"
check_eq "stock b11000: --spec-type omitted" "0" "$(count_occurrences "$T/mid.txt" ':+--spec-type')"
check_eq "stock b11000: --kv-unified kept" "1" "$(count_occurrences "$T/mid.txt" ':+--kv-unified')"
grep -q 'spec-type' "$T/mid.err" && ok "stock b11000: warning names --spec-type" \
    || bad "stock b11000: warning names --spec-type"

# Fork image with unknown upstream build: every gated flag skipped with a
# warning, the server command otherwise intact.
printf '{"images":{},"prism_upstream_build":"unknown"}\n' > "$T/versions-unknown.json"
OM_LLAMA_VERSIONS_FILE="$T/versions-unknown.json" \
    om_llama_command_lines cuda 65536 q8_0 q8_0 14 "startuphakk/prism-llama.cpp_cuda:latest" \
    > "$T/fork.txt" 2> "$T/fork.err"
for flag in "${GATED[@]}"; do
    check_eq "fork unknown build: $flag omitted" "0" "$(count_occurrences "$T/fork.txt" "$flag")"
    grep -q -- "$flag" "$T/fork.err" && ok "fork unknown build: warning for $flag" \
        || bad "fork unknown build: warning for $flag"
done
check_eq "fork unknown build: LLAMA_EXTRA_ARGS still present" "1" "$(count_occurrences "$T/fork.txt" '${LLAMA_EXTRA_ARGS}')"
check_eq "fork unknown build: --parallel still present" "1" "$(count_occurrences "$T/fork.txt" '--parallel')"

# Fork image with a pinned upstream build: the pin is honoured.
printf '{"images":{},"prism_upstream_build":11800}\n' > "$T/versions-pinned.json"
OM_LLAMA_VERSIONS_FILE="$T/versions-pinned.json" \
    om_llama_command_lines cuda 65536 q8_0 q8_0 14 "startuphakk/prism-llama.cpp_cuda:latest" \
    > "$T/fork-pinned.txt" 2> "$T/fork-pinned.err"
check_eq "fork pinned b11800: --spec-type emitted" "1" "$(count_occurrences "$T/fork-pinned.txt" ':+--spec-type')"
check_eq "fork pinned b11800: no warnings" "" "$(cat "$T/fork-pinned.err")"

# ── (xi) install.sh override heredocs: no unescaped backquote (it would run
# the hint as a command while the file is written) ─────────────────────────
# The Vulkan override moved to scripts/lib/llama-compose.sh (shared with
# openmono upgrade); install.sh calls it, so check both files.
bq="$(awk '/cat > "\$OVERRIDE_FILE" <<EOF/{f=1; next} f && /^EOF$/{f=0} f && /(^|[^\\])`/{print FILENAME":"NR": "$0}' "$REPO_DIR/scripts/install.sh" "$REPO_DIR/scripts/lib/llama-compose.sh")"
check_eq "override heredocs (install.sh + lib): no unescaped backquotes" "" "$bq"
check_eq "install.sh: two override heredocs checked" "2" "$(grep -c 'cat > "$OVERRIDE_FILE" <<EOF' "$REPO_DIR/scripts/install.sh")"
check_eq "llama-compose.sh: the Vulkan override heredoc checked" "1" "$(grep -c 'cat > "$OVERRIDE_FILE" <<EOF' "$REPO_DIR/scripts/lib/llama-compose.sh")"
check_eq "install.sh writes the Vulkan override through the lib" "1" "$(grep -cx '    om_llama_write_vulkan_override' "$REPO_DIR/scripts/install.sh")"

# ── (x) Vulkan model loading: --no-mmap before b10875, --load-mode from then ──
# llama.cpp b10875 replaced --mmap/--no-mmap with --load-mode and rejects --no-mmap.
vk() { om_llama_command_lines vulkan 65536 "$@" 2>/dev/null; }
check_eq "vulkan, no image: --no-mmap kept" "1" "$(vk | grep -cx -- '      --no-mmap')"
check_eq "vulkan b10874: --no-mmap" "1" "$(vk q8_0 q8_0 8 ghcr.io/ggml-org/llama.cpp:server-vulkan-b10874 | grep -cx -- '      --no-mmap')"
check_eq "vulkan b10875: --load-mode none" "1" "$(vk q8_0 q8_0 8 ghcr.io/ggml-org/llama.cpp:server-vulkan-b10875 | grep -cxF -- '      --load-mode ${LLAMA_LOAD_MODE:-none}')"
check_eq "vulkan b13119: no --no-mmap" "0" "$(vk q8_0 q8_0 8 ghcr.io/ggml-org/llama.cpp:server-vulkan-b13119 | grep -c -- '--no-mmap')"
check_eq "vulkan b13119 mmap row: --load-mode mmap" "1" "$(vk f16 f16 8 ghcr.io/ggml-org/llama.cpp:server-vulkan-b13119 mmap | grep -cxF -- '      --load-mode ${LLAMA_LOAD_MODE:-mmap}')"
check_eq "vulkan kv defaults follow the arguments" "2" "$(vk f16 f16 8 ghcr.io/ggml-org/llama.cpp:server-vulkan-b13119 | grep -cE -- '--cache-type-[kv] \$\{KV_CACHE_[KV]:-f16\}')"
check_eq "vulkan prism (unknown build): --no-mmap" "1" "$(OM_LLAMA_VERSIONS_FILE="$T/versions-unknown.json" vk q8_0 q8_0 8 startuphakk/prism-llama.cpp_vulkan:latest | grep -cx -- '      --no-mmap')"

# ── (xi) Vulkan: every flag once (llama.cpp warns on a repeat, keeps the last) ──
# Flags of the argument lines (a "-x" or "--xx" word after the indent), repeated ones only.
vk_repeats() { sed -n 's/^      \(-[-a-z]*\).*/\1/p' | sort | uniq -d | tr '\n' ' '; }
check_eq "vulkan: no flag repeated" "" "$(vk q8_0 q8_0 8 ghcr.io/ggml-org/llama.cpp:server-vulkan-b13119 | vk_repeats)"
check_eq "vulkan: -ngl short form gone, --n-gpu-layers once" "0 1" \
    "$(vk | grep -c -- '^      -ngl ') $(vk | grep -cxF -- '      --n-gpu-layers ${N_GPU_LAYERS:-99}')"
check_eq "vulkan: batch / ubatch / ngl defaults 512 / 256 / 99" "$(vk q8_0 q8_0 8 '' none 512 256 99)" "$(vk)"
check_eq "vulkan: batch / ubatch / ngl from the arguments" "3" \
    "$(vk q8_0 q8_0 8 '' none 2048 512 80 | grep -cxE -- '      --(batch-size \$\{LLAMA_BATCH:-2048\}|ubatch-size \$\{LLAMA_UBATCH:-512\}|n-gpu-layers \$\{N_GPU_LAYERS:-80\})')"

# The Qwen4 iGPU override: the row's --batch-size / --ubatch-size become the
# defaults of the shared lines, not a second copy at the end; the rest of the
# row's arguments stay in order.
vk_override() { # <docker args>
    (
        info() { :; }; warn() { :; }
        QWEN4_LLAMA=1 QWEN4_DOCKER_ARGS="$1" QWEN4_CONTEXT=65536 QWEN4_KV=f16 \
            QWEN4_DOCKER_LOAD_MODE=mmap QWEN4_DOCKER_ENV="GGML_VK_ALLOW_GRAPHICS_QUEUE=1" \
            QWEN4_DOCKER_MIN_BUILD=13119 QWEN4_PROFILE=7940hs-vulkan QWEN4_PARALLEL_SLOTS=1
        export QWEN4_LLAMA QWEN4_DOCKER_ARGS QWEN4_CONTEXT QWEN4_KV QWEN4_DOCKER_LOAD_MODE \
            QWEN4_DOCKER_ENV QWEN4_DOCKER_MIN_BUILD QWEN4_PROFILE QWEN4_PARALLEL_SLOTS
        _VULKAN_IMAGE=ghcr.io/ggml-org/llama.cpp:server-vulkan-b13119 _CTX=196608
        OVERRIDE_FILE="$T/vk-override.yml" DOCKER_ENV_FILE="$T/vk.env"
        : > "$DOCKER_ENV_FILE"
        om_llama_write_vulkan_override
        sed -n '/command: >/,$p' "$OVERRIDE_FILE"
    )
}
row='--spec-type draft-mtp --spec-draft-n-max 1 --lazy-mode on -ot per_layer_token_embd=CPU --no-mmproj -cram 2048 --batch-size 2048 --ubatch-size 512'
vko="$(vk_override "$row")"
check_eq "Qwen4 iGPU override: no flag repeated" "" "$(vk_repeats <<<"$vko")"
check_eq "Qwen4 iGPU override: one --batch-size / --ubatch-size / gpu-layers" "1 1 1 0" \
    "$(grep -o -- '--batch-size' <<<"$vko" | wc -l) $(grep -o -- '--ubatch-size' <<<"$vko" | wc -l) $(grep -o -- '--n-gpu-layers' <<<"$vko" | wc -l) $(grep -c -- '-ngl' <<<"$vko")"
check_eq "Qwen4 iGPU override: the row's batch 2048 / ubatch 512" "2" \
    "$(grep -cxE -- '      --(batch-size \$\{LLAMA_BATCH:-2048\}|ubatch-size \$\{LLAMA_UBATCH:-512\})' <<<"$vko")"
check_eq "Qwen4 iGPU override: the other row arguments, in order" \
    "      --spec-type draft-mtp --spec-draft-n-max 1 --lazy-mode on -ot per_layer_token_embd=CPU --no-mmproj -cram 2048" \
    "$(tail -1 <<<"$vko")"
check_eq "Qwen4 iGPU override: a row -ngl becomes the gpu-layers default" "1 0" \
    "$(vk_override '--no-mmproj -ngl 80' | grep -cxF -- '      --n-gpu-layers ${N_GPU_LAYERS:-80}') $(vk_override '--no-mmproj -ngl 80' | grep -c -- '-ngl')"

# The shipped catalog carries the pin key.
command -v jq >/dev/null 2>&1 && {
    jq -e 'has("prism_upstream_build")' "$REPO_DIR/versions.json" >/dev/null \
        && ok "versions.json has prism_upstream_build" || bad "versions.json has prism_upstream_build"
}

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]]
