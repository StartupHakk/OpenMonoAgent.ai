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

# ── (i) No --api-key anywhere in generated output ─────────────────────────────
for f in cuda vulkan cpu; do
    if grep -q -- '--api-key' "$T/$f.yml"; then
        bad "$f: no --api-key anywhere in generated output"
    else
        ok "$f: no --api-key anywhere in generated output"
    fi
done
# The base compose file too.
BASE="$REPO_DIR/docker/docker-compose.yml"
if grep -q -- '--api-key' "$BASE"; then
    bad "base docker-compose.yml: no --api-key anywhere"
else
    ok "base docker-compose.yml: no --api-key anywhere"
fi
# ...and install.sh itself, outside comments (the only live emission path is
# the lib; install.sh must not bake the flag any more).
if grep -n -- '--api-key' "$REPO_DIR/scripts/install.sh" | grep -vq '^\s*[0-9]*:#'; then
    bad "install.sh: no --api-key flag outside comments"
else
    ok "install.sh: no --api-key flag outside comments"
fi

# ── (ii) LLAMA_API_KEY env entry present, exactly once per file ──────────────
for f in cuda vulkan cpu; do
    n="$(count_occurrences "$T/$f.yml" 'LLAMA_API_KEY=${LLAMA_API_KEY:-}')"
    check_eq "$f: LLAMA_API_KEY env entry exactly once" "1" "$n"
done
n="$(count_occurrences "$BASE" 'LLAMA_API_KEY=${LLAMA_API_KEY:-}')"
if awk 'f && /^  [a-z]+:/ { exit } /llama-server:/ { f = 1 } f' "$BASE" | grep -q 'LLAMA_API_KEY=${LLAMA_API_KEY:-}'; then
    ok "base compose: llama-server carries LLAMA_API_KEY env entry"
else
    bad "base compose: llama-server carries LLAMA_API_KEY env entry"
fi
(( n >= 2 )) && ok "base compose: key wired on every service that needs it" \
             || bad "base compose: key wired on every service that needs it (count=$n)"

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
    grep -vE 'image:|deploy:|resources:|reservations:|driver:|count:|capabilities:|devices:|shm_size|group_add|/dev/dri|GGML_VULKAN_DEVICE|RADV_PERFTEST|LLAMA_API_KEY|command: >|environment:|^\s*$' "$1" |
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
assert "--api-key" not in cmd, "api key must not be in command"
if "environment" in svc:
    env = svc["environment"]
    entries = env.values() if isinstance(env, dict) else env
    assert any(str(e).startswith("LLAMA_API_KEY=") for e in entries), "env key missing"
PYEOF
        then ok "YAML parses + llama-server shape valid: $(basename "$f")"
        else bad "YAML parses + llama-server shape valid: $(basename "$f")"
        fi
    done
else
    echo "skip - python3/PyYAML not present (skipping structural YAML validation)"
fi

# ── (viii) om_llama_repair_legacy_api_key repairs old --api-key overrides ───
# Runs the repair (now factored into scripts/lib/llama-compose.sh so the
# tunnel setup script and this test share one implementation) against a
# synthetic legacy override: --api-key baked into the command, no env entry.
# Asserts: no --api-key remains, exactly one LLAMA_API_KEY env line, the
# repair prints nothing to stderr (a bare $ inside the single-quoted awk
# programs; a \$ there makes awk warn "escape sequence not supported"), and
# a second run is a no-op.
repair_legacy_case() { # <name> <with-env-block:0|1>
    local name="$1" with_env="$2" file err
    file="$T/legacy-$name.yml"
    {
        printf 'services:\n  llama-server:\n    image: example.test/server-cuda:test\n'
        if [[ "$with_env" == "1" ]]; then
            printf '    environment:\n      - GLIBC_TUNABLES=glibc.malloc.tcache_count=0\n'
        fi
        printf '    command: >\n'
        printf '      - --model /models/model.gguf\n'
        printf '      - ${LLAMA_API_KEY:+--api-key ${LLAMA_API_KEY}}\n'
        [[ "$with_env" == "1" ]] || printf '    volumes:\n      - ./models:/models:ro\n'
    } > "$file"

    err="$(om_llama_repair_legacy_api_key "$file" 2>&1 >/dev/null)" || true
    if [[ -n "$err" ]]; then
        bad "repair($name): silent (no stderr output: $err)"
    else
        ok "repair($name): silent (no stderr output)"
    fi

    if grep -q -- '--api-key' "$file"; then
        bad "repair($name): --api-key line stripped"
    else
        ok "repair($name): --api-key line stripped"
    fi

    local n
    n="$(grep -c '^      - LLAMA_API_KEY=\${LLAMA_API_KEY:-}$' "$file" || true)"
    if [[ "$n" == "1" ]]; then
        ok "repair($name): LLAMA_API_KEY env entry exactly once"
    else
        bad "repair($name): LLAMA_API_KEY env entry exactly once (got $n)"
    fi

    # Idempotent: a second run must not insert a second entry.
    om_llama_repair_legacy_api_key "$file"
    n="$(grep -c '^      - LLAMA_API_KEY=\${LLAMA_API_KEY:-}$' "$file" || true)"
    if [[ "$n" == "1" ]]; then
        ok "repair($name): idempotent"
    else
        bad "repair($name): idempotent (got $n entries)"
    fi
}
repair_legacy_case "no-env" 0
repair_legacy_case "with-env" 1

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

# The shipped catalog carries the pin key.
command -v jq >/dev/null 2>&1 && {
    jq -e 'has("prism_upstream_build")' "$REPO_DIR/versions.json" >/dev/null \
        && ok "versions.json has prism_upstream_build" || bad "versions.json has prism_upstream_build"
}

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]]
