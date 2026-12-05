#!/usr/bin/env bash
# Shared generator for the llama-server compose fragments that install.sh
# bakes into docker/docker-compose.override.yml. The CUDA / Vulkan / CPU
# variants share the whole command: argument list except a few
# variant-specific middle lines (threads / gpu-layers / mmap / batch sizes),
# so the full list lives here once and install.sh embeds it via $(...).
# Sourced by scripts/install.sh; also sourced directly by
# tests/scripts/test-compose-override.sh so generation can be exercised
# without running the installer.
#
# The emitted text is compose *source*, not expanded output: every runtime
# knob stays a literal ${VAR:-default} / ${VAR:+...} placeholder so a user can
# retune docker/.env and `docker compose up -d llama-server` without
# re-running setup. Command-substitution results are never re-expanded, so
# the placeholders survive verbatim into the generated file.
#
# Optional knobs (unset or empty in docker/.env => the flag is omitted
# entirely, so existing installs keep generating identical llama-server
# argument lines). Compose ${VAR:+...} fires for ANY non-empty value, so
# boolean knobs are enabled by setting them to any non-empty value (use 1 by
# convention) and disabled by leaving them unset or empty — there is no
# "false"/"off" value, those would still enable the flag:
#   LLAMA_SPEC_TYPE           --spec-type <value>   (n-gram self-speculation,
#                               recommended: ngram-mod / ngram-simple; valid
#                               on llama.cpp builds b11723 and newer — the
#                               old --draft/--draft-max flags are gone
#                               upstream and must not be emitted)
#   LLAMA_CACHE_RAM           --cache-ram <MiB>     (host-RAM prompt cache;
#                               upstream default 8192)
#   LLAMA_CTX_CHECKPOINTS     --ctx-checkpoints <N>       (context checkpoints,
#   LLAMA_CHECKPOINT_MIN_STEP --checkpoint-min-step <N>   used by hybrid/
#                               recurrent models to avoid full prompt re-reads)
#   LLAMA_KV_UNIFIED=1        --kv-unified  (any non-empty value enables:
#                               all --parallel slots share one ctx-size KV
#                               pool instead of each seeing only ctx/N tokens)
#   LLAMA_MMPROJ_OFFLOAD=1    --no-mmproj-offload (any non-empty value
#                               enables: keep the vision projector on CPU;
#                               default (unset) stays on GPU — only an option
#                               for small-VRAM hosts)
#   LLAMA_EXTRA_ARGS          appended verbatim (escape hatch)
#
# The API key is deliberately NOT a CLI flag anywhere: --api-key would expose
# the bearer token in `ps`/proc. llama-server reads LLAMA_API_KEY from its own
# environment instead; an empty value enables no key (llama.cpp arg.cpp skips
# empty keys).

# ── Build gating for newer llama-server flags ──────────────────────────────
# Some knobs only exist on newer llama.cpp builds; an older or forked image
# that does not know a flag refuses to start. When the generator is given the
# image ref, each gated flag is emitted only if the image's upstream build is
# at least the flag's floor; otherwise the line is omitted and a warning goes
# to stderr. Floors: --spec-type b11723 (n-gram self-speculation); the others
# are all documented in the b10969 server README, so b10969 is a verified
# floor for them (they may be older).
#
# Build numbers: stock images carry it in the tag (server-cuda-b12110). Fork
# images (Prism) record their upstream base in versions.json as
# "prism_upstream_build"; "unknown" (the default) skips every gated flag.
OM_LLAMA_FLAG_FLOORS=(
    "LLAMA_SPEC_TYPE:--spec-type:11723"
    "LLAMA_CACHE_RAM:--cache-ram:10969"
    "LLAMA_CTX_CHECKPOINTS:--ctx-checkpoints:10969"
    "LLAMA_CHECKPOINT_MIN_STEP:--checkpoint-min-step:10969"
    "LLAMA_KV_UNIFIED:--kv-unified:10969"
)

# om_llama_versions_catalog — path of the repo versions.json (overridable for tests).
om_llama_versions_catalog() {
    if [[ -n "${OM_LLAMA_VERSIONS_FILE:-}" ]]; then
        printf '%s' "$OM_LLAMA_VERSIONS_FILE"
    else
        printf '%s' "$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)/versions.json"
    fi
}

# om_llama_image_build <image-ref>
#   Prints the upstream llama.cpp build number of an image, or "unknown".
om_llama_image_build() {
    local image="$1" build="" catalog
    if [[ "$image" =~ :server(-[a-z0-9]+)?-b([0-9]+)$ ]]; then
        printf '%s' "${BASH_REMATCH[2]}"
        return 0
    fi
    if [[ "$image" == *prism* ]]; then
        catalog="$(om_llama_versions_catalog)"
        if [[ -f "$catalog" ]] && command -v jq >/dev/null 2>&1; then
            build="$(jq -r '.prism_upstream_build // "unknown" | tostring' "$catalog" 2>/dev/null || true)"
        fi
    fi
    [[ "$build" =~ ^[0-9]+$ ]] && printf '%s' "$build" || printf 'unknown'
}

# om_llama_flag_supported <floor> <build> — true when build is numeric and >= floor.
om_llama_flag_supported() {
    local floor="$1" build="$2"
    [[ "$build" =~ ^[0-9]+$ ]] && (( build >= floor ))
}

# om_llama_command_lines <variant> <ctx> [kv_k] [kv_v] [threads] [image]
#
#   variant  cuda | vulkan | cpu
#   ctx      default --ctx-size (installer-computed context budget)
#   kv_k     default --cache-type-k for cuda (others bake q8_0)
#   kv_v     default --cache-type-v for cuda
#   threads  default --threads for cuda/cpu (vulkan bakes 8; cpu callers pass
#            the physical-core count)
#   image    optional image ref; when given, flags the image's build does not
#            support are omitted (see OM_LLAMA_FLAG_FLOORS). Without it every
#            knob line is emitted, as before.
#
# Prints the llama-server command: argument lines, one per line, 6-space
# indented to match the `command: >` block shape. The optional-knob lines are
# identical for every variant — that equality is asserted by the test.
om_llama_command_lines() {
    local variant="$1" ctx="$2"
    local kv_k="${3:-q8_0}" kv_v="${4:-q8_0}" threads="${5:-8}" image="${6:-}"

    cat <<EOF
      --model /models/\${MODEL_NAME}
      --alias \${MODEL_ALIAS:-model}
      --host 0.0.0.0
      --port 7474
      --ctx-size \${CTX_SIZE:-${ctx}}
EOF

    case "$variant" in
        cuda)
            cat <<EOF
      --threads \${LLAMA_THREADS:-${threads}}
      --n-gpu-layers \${N_GPU_LAYERS:-99}
      --flash-attn \${LLAMA_FLASH_ATTN:-on}
      --cache-type-k \${KV_CACHE_K:-${kv_k}}
      --cache-type-v \${KV_CACHE_V:-${kv_v}}
      --batch-size \${LLAMA_BATCH:-2048}
      --ubatch-size \${LLAMA_UBATCH:-1024}
EOF
            ;;
        vulkan)
            # -ngl and --n-gpu-layers are both passed: harmless duplicate that
            # predates this lib — kept so regenerated overrides stay identical.
            cat <<'EOF'
      --no-mmap
      --threads ${LLAMA_THREADS:-8}
      --threads-batch ${LLAMA_THREADS:-8}
      --batch-size ${LLAMA_BATCH:-512}
      --ubatch-size ${LLAMA_UBATCH:-256}
      -ngl ${N_GPU_LAYERS:-99}
      --n-gpu-layers ${N_GPU_LAYERS:-99}
      --flash-attn ${LLAMA_FLASH_ATTN:-on}
      --cache-type-k ${KV_CACHE_K:-q8_0}
      --cache-type-v ${KV_CACHE_V:-q8_0}
EOF
            ;;
        cpu)
            cat <<EOF
      --threads \${LLAMA_THREADS:-${threads}}
      --threads-batch \${LLAMA_THREADS:-${threads}}
      --batch-size \${LLAMA_BATCH:-2048}
      --ubatch-size \${LLAMA_UBATCH:-1024}
      --flash-attn \${LLAMA_FLASH_ATTN:-on}
      --cache-type-k \${KV_CACHE_K:-q8_0}
      --cache-type-v \${KV_CACHE_V:-q8_0}
EOF
            ;;
        *)
            echo "om_llama_command_lines: unknown variant: $variant" >&2
            return 2
            ;;
    esac

    cat <<EOF
      --parallel \${INFERENCE_PARALLEL:-1}
      --jinja
      --reasoning off
      --metrics \${MODEL_MMPROJ:+--mmproj /models/\${MODEL_MMPROJ} --image-min-tokens 1024 --image-max-tokens 1280}
EOF

    local build="" entry var flag floor
    [[ -n "$image" ]] && build="$(om_llama_image_build "$image")"
    for entry in "${OM_LLAMA_FLAG_FLOORS[@]}"; do
        IFS=: read -r var flag floor <<<"$entry"
        if [[ -n "$image" ]] && ! om_llama_flag_supported "$floor" "$build"; then
            echo "llama-compose: warning: image $image (build $build) may not support $flag (needs b$floor); omitting $var" >&2
            continue
        fi
        if [[ "$var" == "LLAMA_KV_UNIFIED" ]]; then
            printf '      ${%s:+%s}\n' "$var" "$flag"
        else
            printf '      ${%s:+%s ${%s}}\n' "$var" "$flag" "$var"
        fi
    done

    cat <<EOF
      \${LLAMA_MMPROJ_OFFLOAD:+--no-mmproj-offload}
      \${LLAMA_EXTRA_ARGS}
EOF
}

# om_llama_api_key_env_lines
#
# Prints the llama-server environment: entry that carries the bearer key into
# the container without putting it in argv. Empty value = no key enforced.
# 6-space indented for the list-style environment: blocks used everywhere.
om_llama_api_key_env_lines() {
    printf '      - LLAMA_API_KEY=${LLAMA_API_KEY:-}\n'
}

# om_llama_repair_legacy_api_key <override-file>
#
# Repair an installer-generated docker-compose.override.yml that predates the
# API key env wiring: older installs baked the key into the llama-server
# command as an --api-key argv flag (visible in `ps`) or omitted it entirely.
# Strip any --api-key command line, then ensure the LLAMA_API_KEY environment
# entry exists — inserted after the first environment: line, or before the
# first deploy/volumes/ports/healthcheck block when there is no env block.
# Idempotent. The awk programs are single-quoted so the shell does not expand
# the ${...}; inside the awk string the placeholder must be written WITHOUT a
# backslash — "\$" is an unknown escape that makes awk warn on stderr.
om_llama_repair_legacy_api_key() {
    local file="$1"
    local tmp="$file.tmp.$$"

    if grep -q -- '--api-key' "$file"; then
        grep -v -- '--api-key' "$file" > "$tmp" || { rm -f "$tmp"; return 1; }
        mv "$tmp" "$file"
    fi

    grep -q 'LLAMA_API_KEY=' "$file" && return 0

    if grep -qE '^    environment:' "$file"; then
        awk '!done && /^    environment:/ { print; print "      - LLAMA_API_KEY=${LLAMA_API_KEY:-}"; done=1; next } { print }' \
            "$file" > "$tmp" || { rm -f "$tmp"; return 1; }
    else
        awk '!done && /^    (deploy|volumes|ports|healthcheck):/ { print "    environment:"; print "      - LLAMA_API_KEY=${LLAMA_API_KEY:-}"; done=1 } { print }' \
            "$file" > "$tmp" || { rm -f "$tmp"; return 1; }
    fi
    mv "$tmp" "$file"
}
