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
# The API key is deliberately NOT a CLI flag or an environment value anywhere:
# --api-key would expose the bearer token in `ps`/proc, and a LLAMA_API_KEY
# container env var in `docker inspect`. llama-server reads it from the
# llama_api_key compose secret instead (LLAMA_ARG_API_KEY_FILE, the environment
# form of --api-key-file, which holds only the path).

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
# llama.cpp b10875 replaced --mmap / --no-mmap / --mlock with --load-mode and
# rejects --no-mmap from then on ("invalid argument"), so the Vulkan command
# uses --load-mode on those builds.
OM_LLAMA_LOAD_MODE_BUILD=10875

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

# om_llama_command_lines <variant> <ctx> [kv_k] [kv_v] [threads] [image] [load_mode] [batch] [ubatch] [ngl]
#
#   variant  cuda | vulkan | cpu
#   ctx      default --ctx-size (installer-computed context budget)
#   kv_k     default --cache-type-k for cuda and vulkan (cpu bakes q8_0)
#   kv_v     default --cache-type-v for cuda and vulkan
#   threads  default --threads for cuda/cpu (vulkan bakes 8; cpu callers pass
#            the physical-core count)
#   image    optional image ref; when given, flags the image's build does not
#            support are omitted (see OM_LLAMA_FLAG_FLOORS). Without it every
#            knob line is emitted, as before.
#   load_mode vulkan only: default --load-mode (none|mmap|...) for images at
#            or after b10875, where llama.cpp replaced --mmap/--no-mmap with
#            --load-mode and refuses --no-mmap. "none" (the default) is the old
#            --no-mmap behaviour. Older, unknown (Prism) or no image: --no-mmap.
#   batch / ubatch / ngl
#            vulkan only: defaults for --batch-size (512), --ubatch-size (256)
#            and --n-gpu-layers (99). A Qwen4 iGPU row passes its own values
#            here instead of repeating the flags (see om_llama_write_vulkan_override).
#
# Prints the llama-server command: argument lines, one per line, 6-space
# indented to match the `command: >` block shape. The optional-knob lines are
# identical for every variant — that equality is asserted by the test.
om_llama_command_lines() {
    local variant="$1" ctx="$2"
    local kv_k="${3:-q8_0}" kv_v="${4:-q8_0}" threads="${5:-8}" image="${6:-}" load_mode="${7:-none}"
    local batch="${8:-512}" ubatch="${9:-256}" ngl="${10:-99}"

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
            # Each flag once: llama.cpp warns on a repeated flag and keeps the last
            # value (-ngl is the short form of --n-gpu-layers).
            if [[ -n "$image" ]] && om_llama_flag_supported "$OM_LLAMA_LOAD_MODE_BUILD" "$(om_llama_image_build "$image")"; then
                printf '      --load-mode ${LLAMA_LOAD_MODE:-%s}\n' "$load_mode"
            else
                printf '      --no-mmap\n'
            fi
            cat <<EOF
      --threads \${LLAMA_THREADS:-8}
      --threads-batch \${LLAMA_THREADS:-8}
      --batch-size \${LLAMA_BATCH:-${batch}}
      --ubatch-size \${LLAMA_UBATCH:-${ubatch}}
      --n-gpu-layers \${N_GPU_LAYERS:-${ngl}}
      --flash-attn \${LLAMA_FLASH_ATTN:-on}
      --cache-type-k \${KV_CACHE_K:-${kv_k}}
      --cache-type-v \${KV_CACHE_V:-${kv_v}}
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
# Prints the llama-server environment: entry that points llama-server at the
# key file (the llama_api_key secret, mounted by docker-compose.yml) without
# putting the key in argv or the container environment.
# 6-space indented for the list-style environment: blocks used everywhere.
om_llama_api_key_env_lines() {
    printf '      - LLAMA_ARG_API_KEY_FILE=/run/secrets/llama_api_key\n'
}

# A command line carrying the key as argv: --api-key followed by a space, a
# closing brace or the end of the line (never --api-key-file).
OM_LLAMA_ARGV_KEY_RE='--api-key([[:space:]}]|$)'

# om_llama_override_needs_key_repair <override-file>
#
# True when an override still carries the key as argv or as a LLAMA_API_KEY
# environment entry, or lacks the key-file entry.
om_llama_override_needs_key_repair() {
    local file="$1"
    [[ -f "$file" ]] || return 1
    grep -qE -- "$OM_LLAMA_ARGV_KEY_RE" "$file" && return 0
    grep -qE '^[[:space:]]*-[[:space:]]*LLAMA_API_KEY=' "$file" && return 0
    grep -q 'LLAMA_ARG_API_KEY_FILE=' "$file" && return 1
    return 0
}

# om_llama_repair_legacy_api_key <override-file>
#
# Repair an installer-generated docker-compose.override.yml from an older
# install: it baked the key into the llama-server command as an --api-key argv
# flag (visible in `ps`), passed it as a LLAMA_API_KEY environment entry
# (visible in `docker inspect`), or had neither. Strip both, then ensure the
# LLAMA_ARG_API_KEY_FILE entry exists — inserted after the first environment:
# line, or before the first deploy/volumes/ports/healthcheck block when there
# is no env block. Idempotent. The awk programs are single-quoted so the shell
# does not expand anything; inside them no "\$" escapes (awk warns on stderr).
om_llama_repair_legacy_api_key() {
    local file="$1"
    local tmp="$file.tmp.$$"
    local entry='      - LLAMA_ARG_API_KEY_FILE=/run/secrets/llama_api_key'

    if grep -qE -- "$OM_LLAMA_ARGV_KEY_RE" "$file" || grep -qE '^[[:space:]]*-[[:space:]]*LLAMA_API_KEY=' "$file"; then
        grep -vE -- "$OM_LLAMA_ARGV_KEY_RE" "$file" | grep -vE '^[[:space:]]*-[[:space:]]*LLAMA_API_KEY=' > "$tmp" \
            || true
        [[ -s "$tmp" ]] || { rm -f "$tmp"; return 1; }
        cat "$tmp" > "$file" && rm -f "$tmp"
    fi

    grep -q 'LLAMA_ARG_API_KEY_FILE=' "$file" && return 0

    if grep -qE '^    environment:' "$file"; then
        awk -v e="$entry" '!done && /^    environment:/ { print; print e; done=1; next } { print }' \
            "$file" > "$tmp" || { rm -f "$tmp"; return 1; }
    else
        awk -v e="$entry" '!done && /^    (deploy|volumes|ports|healthcheck):/ { print "    environment:"; print e; done=1 } { print }' \
            "$file" > "$tmp" || { rm -f "$tmp"; return 1; }
    fi
    cat "$tmp" > "$file" && rm -f "$tmp"
}

# om_llama_saved_load_mode <qwen4-server.json> <model-name>
#
# Prints the load mode of the saved Qwen4 decision when it is a Docker llama
# row (the 780M rows) serving <model-name>; prints nothing otherwise.
om_llama_saved_load_mode() {
    local json="$1" model="$2"
    [[ -f "$json" && -n "$model" ]] && command -v jq >/dev/null 2>&1 || return 0
    jq -r --arg m "$model" \
        'if .use_qwen4 == true and .backend == "llama" and .model_file == $m then (.docker.load_mode // "") else "" end' \
        "$json" 2>/dev/null || true
}

# om_llama_repair_no_mmap <override-file> <image> [load_mode]
#
# An override generated before the --load-mode change passes --no-mmap, which
# llama.cpp b10875 and newer refuse. When <image> is a stock build at or after
# b10875 (Prism and unknown builds are left alone), replace that one line with
# --load-mode ${LLAMA_LOAD_MODE:-<load_mode>} (default none, the old --no-mmap
# behaviour), after a same-directory timestamped backup. Nothing else in the
# file changes. Idempotent. Returns 0 when it changed the file, 1 when nothing
# was needed, 2 on an error. Prints the backup path on success.
om_llama_repair_no_mmap() {
    local file="$1" image="$2" mode="${3:-none}" build bak tmp
    [[ -f "$file" ]] || return 1
    grep -qE '^[[:space:]]*--no-mmap[[:space:]]*$' "$file" || return 1
    [[ "$image" == *prism* ]] && return 1
    grep -q 'prism-llama.cpp' "$file" && return 1
    build="$(om_llama_image_build "$image")"
    om_llama_flag_supported "$OM_LLAMA_LOAD_MODE_BUILD" "$build" || return 1
    [[ "$mode" =~ ^[a-z+]+$ ]] || mode="none"
    bak="$file.bak.$(date +%Y%m%d-%H%M%S)"
    [[ -e "$bak" ]] && bak="$bak.$$"
    cp -p "$file" "$bak" || return 2
    tmp="$file.tmp.$$"
    awk -v m="$mode" '
        /^[[:space:]]*--no-mmap[[:space:]]*$/ {
            match($0, /^[[:space:]]*/)
            printf "%s--load-mode ${LLAMA_LOAD_MODE:-%s}\n", substr($0, 1, RLENGTH), m
            next
        }
        { print }' "$file" > "$tmp" || { rm -f "$tmp"; return 2; }
    cat "$tmp" > "$file" && rm -f "$tmp" || return 2
    printf '%s' "$bak"
}

# om_llama_write_vulkan_override
#
# Writes the AMD Radeon 780M iGPU / Vulkan override to $OVERRIDE_FILE. Shared by
# scripts/install.sh and `openmono upgrade` (switching a box to a new default
# Qwen4 iGPU row), so both write the same file. Reads the shell view
# `scripts/qwen4.sh detect` prints (QWEN4_LLAMA, QWEN4_DOCKER_ARGS,
# QWEN4_CONTEXT, QWEN4_KV, QWEN4_DOCKER_LOAD_MODE, QWEN4_DOCKER_ENV,
# QWEN4_DOCKER_MIN_BUILD, QWEN4_PROFILE, QWEN4_PARALLEL_SLOTS) plus
# _VULKAN_IMAGE, _CTX (the default context) and DOCKER_ENV_FILE. Sets _CTX,
# _VK_KV, _VK_LOAD_MODE, _VK_BATCH, _VK_UBATCH, _VK_NGL, _QWEN4_VK_ARGS and
# _QWEN4_VK_ENV for the caller's summary. The caller defines info and warn.
#
# A row flag the shared command already has (--batch-size, --ubatch-size,
# -ngl / --n-gpu-layers) becomes that line's default instead of a second copy,
# so each flag appears once and docker/.env (LLAMA_BATCH, ...) still tunes it.
om_llama_write_vulkan_override() {
    # Qwen4 iGPU row (scripts/qwen4-profiles.json "docker"): its context, KV,
    # draft (MTP) flags and environment go into this override; the caller sets slots.
    _QWEN4_VK_ARGS=""
    _QWEN4_VK_ENV=""
    _VK_KV="q8_0"
    _VK_LOAD_MODE="none"
    _VK_BATCH=512
    _VK_UBATCH=256
    _VK_NGL=99
    if [ "${QWEN4_LLAMA:-0}" = "1" ] && [ -n "${QWEN4_DOCKER_ARGS:-}" ]; then
        [ "${QWEN4_CONTEXT:-0}" -gt 0 ] && _CTX="$QWEN4_CONTEXT"
        local -a _vk_in=() _vk_rest=()
        local _vk_i=0
        read -r -a _vk_in <<<"$QWEN4_DOCKER_ARGS"
        while [ "$_vk_i" -lt "${#_vk_in[@]}" ]; do
            case "${_vk_in[$_vk_i]}" in
                --batch-size)          _VK_BATCH="${_vk_in[$((_vk_i + 1))]}";  _vk_i=$((_vk_i + 2)) ;;
                --ubatch-size)         _VK_UBATCH="${_vk_in[$((_vk_i + 1))]}"; _vk_i=$((_vk_i + 2)) ;;
                -ngl|--n-gpu-layers)   _VK_NGL="${_vk_in[$((_vk_i + 1))]}";    _vk_i=$((_vk_i + 2)) ;;
                *) _vk_rest+=("${_vk_in[$_vk_i]}"); _vk_i=$((_vk_i + 1)) ;;
            esac
        done
        _QWEN4_VK_ARGS="${_vk_rest[*]}"
        _VK_KV="${QWEN4_KV:-q8_0}"
        _VK_LOAD_MODE="${QWEN4_DOCKER_LOAD_MODE:-none}"
        for _kv_pair in ${QWEN4_DOCKER_ENV:-}; do
            _QWEN4_VK_ENV="${_QWEN4_VK_ENV}      - ${_kv_pair}"$'\n'
        done
        _vk_build="$(om_llama_image_build "$_VULKAN_IMAGE")"
        if ! om_llama_flag_supported "${QWEN4_DOCKER_MIN_BUILD:-0}" "$_vk_build"; then
            warn "Qwen4 ${QWEN4_PROFILE:-} needs llama.cpp b${QWEN4_DOCKER_MIN_BUILD} or newer for the MTP draft flags; $_VULKAN_IMAGE is build ${_vk_build}."
        fi
        # An earlier 'openmono upgrade' may have left an older LLAMA_IMAGE in docker/.env,
        # which wins over this file's default. Point it at the pinned image instead.
        if [ -f "$DOCKER_ENV_FILE" ] && grep -q '^LLAMA_IMAGE=' "$DOCKER_ENV_FILE"; then
            _env_img="$(sed -n 's/^LLAMA_IMAGE=//p' "$DOCKER_ENV_FILE" | tail -1)"
            if ! om_llama_flag_supported "${QWEN4_DOCKER_MIN_BUILD:-0}" "$(om_llama_image_build "$_env_img")"; then
                grep -v '^LLAMA_IMAGE=' "$DOCKER_ENV_FILE" > "${DOCKER_ENV_FILE}.tmp" || true
                printf 'LLAMA_IMAGE=%s\n' "$_VULKAN_IMAGE" >> "${DOCKER_ENV_FILE}.tmp"
                mv "${DOCKER_ENV_FILE}.tmp" "$DOCKER_ENV_FILE"
                info "docker/.env LLAMA_IMAGE: $_env_img → $_VULKAN_IMAGE (Qwen4 needs b${QWEN4_DOCKER_MIN_BUILD}+)"
            fi
        fi
        info "Qwen4 on the iGPU: ${QWEN4_PROFILE:-}, context $_CTX, ${QWEN4_PARALLEL_SLOTS:-1} slot(s), KV $_VK_KV, load mode $_VK_LOAD_MODE, image $_VULKAN_IMAGE"
    fi

    cat > "$OVERRIDE_FILE" <<EOF
# AMD Radeon 780M iGPU / Vulkan configuration (auto-generated by install.sh)
# Runtime knobs resolve from docker/.env (installer defaults after each :-)
# so tuning never needs a re-run: edit docker/.env, then
# \`docker compose up -d llama-server\`.
# NOTE: models volume + host port mapping come from the base compose file.
services:
  llama-server:
    image: \${LLAMA_IMAGE:-$_VULKAN_IMAGE}
    devices:
      - /dev/dri:/dev/dri
    group_add:
      - "44"
      - "109"
    shm_size: "4gb"
    environment:
$(om_llama_api_key_env_lines)
      - GGML_VULKAN_DEVICE=0
      - RADV_PERFTEST=compute
${_QWEN4_VK_ENV}    command: >
$(om_llama_command_lines vulkan "$_CTX" "$_VK_KV" "$_VK_KV" 8 "$_VULKAN_IMAGE" "$_VK_LOAD_MODE" "$_VK_BATCH" "$_VK_UBATCH" "$_VK_NGL")${_QWEN4_VK_ARGS:+
      ${_QWEN4_VK_ARGS}}
EOF
}
