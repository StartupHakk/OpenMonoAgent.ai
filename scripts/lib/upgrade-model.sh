#!/usr/bin/env bash
# ──────────────────────────────────────────────────────────────────────────────
# OpenMono.ai — `openmono upgrade`: the default-model check, the opt-in switch,
# and the post-restart health check with automatic rollback.
#
# A release can change what a fresh `openmono setup` installs on a given
# machine (for example Muse Glimmer 1.5 30B on a Ryzen 9 7940HS brick with 32 GB RAM). The
# upgrade never changes the model on its own; it runs in this order:
#
#   1. selection  om_um_plan     what fresh setup would pick here, from the same
#                                selector setup uses (scripts/qwen4.sh decide over
#                                scripts/qwen4-profiles.json), compared with the
#                                installed model / profile.
#   2. prompt     om_um_choose   unchanged: nothing. Changed: ask on a terminal
#                                (default No); --switch-model says yes; without a
#                                terminal, keep the model and print a hint.
#   3. download   om_um_prepare  setup's own prepare path (qwen4.sh prepare, the
#                                draft layer included) while the current server
#                                keeps running. A failure restores every state
#                                file and leaves the box as it was.
#   4. swap       om_um_swap_llama / om_um_swap_strata
#                                image + model + config in one step, one restart.
#   5. verify     om_um_verify_inference
#                                /health, then a one-token completion.
#   6. rollback   on a failed check: the .bak files, the previous image tag and
#                                the previous model settings, one more restart.
#
# Only switches that keep the inference backend are done here: a llama.cpp iGPU
# box moving to a Qwen4 iGPU row, and a Qwen4 Strata box moving to another
# Qwen4 row or gaining the draft layer. Anything else (llama.cpp to Strata, a
# different Strata build) prints the setup command instead.
#
# Sourced by the openmono CLI (and the tests). The caller provides info, warn,
# err, ok, _env_get (docker/.env reader), REPO_DIR and DOCKER_DIR, plus the
# scripts/lib/versions.sh, curl-key.sh and llama-compose.sh functions.
# ──────────────────────────────────────────────────────────────────────────────

# The draft layer Strata's setup fetches (the model's MTP head: 31 BF16 tensors,
# measured on a real prepare at about 1.7 GB downloaded, about 0.9 GB on disk
# once packed). The repo has no byte count for it, so this is the measured value.
OM_UM_DRAFT_SIZE="1.7 GB"

om_um_state_dir() { printf '%s' "${OPENMONO_STATE_DIR:-$HOME/.openmono}"; }
om_um_qwen4_sh()  { printf '%s' "${OM_UM_QWEN4_SH:-$REPO_DIR/scripts/qwen4.sh}"; }
om_um_tier_sh()   { printf '%s' "${OM_UM_TIER_SH:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/hardware-tier.sh}"; }
om_um_override()  { printf '%s' "$DOCKER_DIR/docker-compose.override.yml"; }

# The applied inference port (docker/.env), as the server publishes it.
om_um_port() {
    local p
    p="$(_env_get INFERENCE_PORT)"
    [[ -n "$p" ]] || p="$(_env_get LLAMA_PORT)"
    printf '%s' "${p:-7474}"
}

# settings.json as the CLI resolves it (_settings_file), else the state dir copy.
om_um_settings() {
    if command -v _settings_file >/dev/null 2>&1; then
        _settings_file
    else
        printf '%s/settings.json' "$(om_um_state_dir)"
    fi
}

# KEY=value from a dotenv-style file ($1), quotes stripped. Empty when absent.
om_um_file_get() {
    local file="$1" key="$2" v
    [[ -f "$file" ]] || return 0
    v="$(sed -n "s/^${key}=//p" "$file" 2>/dev/null | tail -1)"
    v="${v%\"}"; v="${v#\"}"
    printf '%s' "$v"
}

# 0 when this run may ask a question. OPENMONO_UPGRADE_INTERACTIVE=1|0 forces it.
om_um_interactive() {
    case "${OPENMONO_UPGRADE_INTERACTIVE:-auto}" in
        1|yes|true) return 0 ;;
        0|no|false) return 1 ;;
    esac
    [[ -t 0 && -t 1 ]]
}

# ── backups (snapshot / restore) ─────────────────────────────────────────────
# Every file the switch or a restart may change is copied to <file>.bak.<stamp>
# first (the same naming as the --no-mmap repair). A file that did not exist is
# recorded too, so a restore removes what the failed attempt created.
OM_UM_SNAPSHOT=""

om_um_snapshot_reset() { OM_UM_SNAPSHOT=""; }

# om_um_snapshot_add <file>...  (a file already in the snapshot is skipped)
om_um_snapshot_add() {
    local f bak stamp
    stamp="$(date +%Y%m%d-%H%M%S)"
    for f in "$@"; do
        [[ -n "$f" ]] || continue
        if printf '%s\n' "$OM_UM_SNAPSHOT" | cut -d'|' -f1 | grep -qxF -- "$f"; then
            continue
        fi
        if [[ -f "$f" ]]; then
            bak="$f.bak.$stamp"
            [[ -e "$bak" ]] && bak="$bak.$$"
            cp -p "$f" "$bak" || return 1
        else
            bak=""
        fi
        OM_UM_SNAPSHOT="${OM_UM_SNAPSHOT}${f}|${bak}"$'\n'
    done
}

# Put every snapshotted file back (and remove files that did not exist).
om_um_snapshot_restore() {
    local line f bak
    while IFS= read -r line; do
        [[ -n "$line" ]] || continue
        f="${line%%|*}"; bak="${line#*|}"
        if [[ -n "$bak" && -f "$bak" ]]; then
            cp -p "$bak" "$f"
        elif [[ -z "$bak" ]]; then
            rm -f "$f"
        fi
    done <<<"$OM_UM_SNAPSHOT"
}

# Drop the backups this snapshot made (nothing changed after all).
om_um_snapshot_discard() {
    local b
    while IFS= read -r b; do
        [[ -n "$b" && "$b" == *.bak.* ]] && rm -f "$b"
    done < <(om_um_snapshot_backups)
    OM_UM_SNAPSHOT=""
}

# The backup paths, one per line (for the report).
om_um_snapshot_backups() {
    printf '%s' "$OM_UM_SNAPSHOT" | cut -d'|' -f2 | sed '/^$/d'
}

# ── verify ───────────────────────────────────────────────────────────────────
om_um_curl() {
    om_bearer_curl "$(_env_get LLAMA_API_KEY)" "$@"
}

# om_um_verify_inference <port> [model]
# /health until it answers (and reports loaded when it says), then one
# completion of one token. OPENMONO_UPGRADE_HEALTH_TIMEOUT (seconds, default
# 600: a large model can take minutes to load) and _STEP (default 5).
om_um_verify_inference() {
    local port="${1:-7474}" model="${2:-}" timeout="${OPENMONO_UPGRADE_HEALTH_TIMEOUT:-600}"
    local step="${OPENMONO_UPGRADE_HEALTH_STEP:-5}" waited=0 body healthy=0 req
    local base="http://127.0.0.1:${port}"
    while :; do
        if body="$(om_um_curl -sf -m 10 "$base/health" 2>/dev/null)"; then
            if ! grep -q '"loaded"' <<<"$body" || grep -qE '"loaded": *true' <<<"$body"; then
                healthy=1; break
            fi
        fi
        (( waited >= timeout )) && break
        sleep "$step"; waited=$((waited + step))
    done
    if [[ "$healthy" != "1" ]]; then
        warn "Health check: no healthy answer from $base/health after ${timeout}s."
        return 1
    fi
    req='{"messages":[{"role":"user","content":"Reply with OK."}],"max_tokens":1,"temperature":0}'
    if [[ -n "$model" ]]; then
        req="$(jq -cn --arg m "$model" --argjson r "$req" '$r + {model: $m}')"
    fi
    if ! om_um_curl -sf -m 300 -H 'Content-Type: application/json' -d "$req" \
            "$base/v1/chat/completions" 2>/dev/null | jq -e '(.choices | length) > 0' >/dev/null 2>&1; then
        warn "Health check: $base/health answers but a one-token completion failed."
        return 1
    fi
    return 0
}

# ── 1. selection ─────────────────────────────────────────────────────────────
# om_um_plan <backend llama|strata> <llama flavor>
# Sets OM_UM_STATUS (unchanged | switch | hint | locked), OM_UM_KIND (model |
# draft), OM_UM_DECISION (the selector's JSON), OM_UM_TARGET_BACKEND,
# OM_UM_TARGET_PROFILE, OM_UM_TARGET_LABEL, OM_UM_CURRENT_LABEL,
# OM_UM_DOWNLOAD_SIZE (with its unit), OM_UM_KEY and OM_UM_LOCK_COMP.
om_um_plan() {
    local backend="$1" flavor="${2:-}" state amd decision
    OM_UM_STATUS="unchanged"; OM_UM_KIND="model"; OM_UM_DECISION=""
    OM_UM_TARGET_BACKEND=""; OM_UM_TARGET_PROFILE=""; OM_UM_TARGET_LABEL=""
    OM_UM_CURRENT_LABEL=""; OM_UM_DOWNLOAD_SIZE="0 GiB"; OM_UM_KEY=""; OM_UM_LOCK_COMP=""
    command -v jq >/dev/null 2>&1 && command -v python3 >/dev/null 2>&1 || return 0
    state="$(om_um_state_dir)"
    # The same inputs setup gives the selector: the iGPU (Vulkan) mode chosen at
    # setup is recorded in docker/.env.
    amd="$(_env_get AMD_IGPU_MODE)"
    local tier
    tier="$(AMD_IGPU_MODE="${amd:-0}" bash "$(om_um_tier_sh)" decide 2>/dev/null || true)"
    local sflavor=""
    [[ "$backend" == "strata" ]] && sflavor="$(om_um_file_get "$state/strata.env" STRATA_FLAVOR)"
    if [[ "$backend" == "strata" && "$sflavor" != qwen4-* ]]; then
        : # Flash-Next and other opt-in Strata flavors stay unchanged.
    elif [[ -z "${OPENMONO_QWEN4_PROFILE:-}" ]] && jq -e '.use_glimmer == true' >/dev/null 2>&1 <<<"$tier"; then
        local cur weights
        weights="Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf"
        OM_UM_TARGET_BACKEND="glimmer"
        OM_UM_TARGET_PROFILE="$(jq -r '.profile_id' <<<"$tier")"
        OM_UM_TARGET_LABEL="Muse Glimmer 1.5 30B UD-Q4_K_XL (profile ${OM_UM_TARGET_PROFILE})"
        OM_UM_KEY="${OM_UM_TARGET_PROFILE}|$weights"
        OM_UM_DOWNLOAD_SIZE="17.6 GiB"
        if [[ "$backend" == "llama" ]]; then
            cur="$(_env_get MODEL_NAME)"
            OM_UM_CURRENT_LABEL="${cur:-unknown model}"
            [[ "$cur" == "$weights" ]] && return 0
        elif [[ "$backend" == "glimmer" ]]; then
            OM_UM_CURRENT_LABEL="Muse Glimmer 1.5 30B"
            return 0
        else
            OM_UM_CURRENT_LABEL="${backend:-unknown backend}"
        fi
        # Host-native Glimmer is a different backend from llama.cpp Docker or Strata.
        OM_UM_STATUS="hint"
        return 0
    fi
    decision="$(AMD_IGPU_MODE="${amd:-0}" bash "$(om_um_qwen4_sh)" decide 2>/dev/null)" || return 0
    jq -e . >/dev/null 2>&1 <<<"$decision" || return 0
    OM_UM_DECISION="$decision"
    # Setup's auto pick (mc_auto_pick): Qwen4 whenever a row matches, unless the
    # disk is slow. Without a Qwen4 row this check has nothing to compare.
    [[ "$(jq -r '.use_qwen4' <<<"$decision")" == "true" ]] || return 0
    [[ "$(jq -r '.slow_disk // false' <<<"$decision")" == "true" ]] && return 0

    local tb tp tf tname tquant
    tb="$(jq -r '.backend' <<<"$decision")"
    tp="$(jq -r '.profile_id' <<<"$decision")"
    tf="$(jq -r '.model_file // empty' <<<"$decision")"
    tname="$(jq -r '.model_name // "Qwen4"' <<<"$decision")"
    tquant="$(jq -r '.quant_label // .quant // empty' <<<"$decision")"
    OM_UM_TARGET_BACKEND="$tb"; OM_UM_TARGET_PROFILE="$tp"
    OM_UM_TARGET_LABEL="$tname${tquant:+ $tquant} (profile $tp)"
    OM_UM_KEY="$tp|$tf"

    local models_dir="$REPO_DIR/models"
    if [[ "$backend" == "strata" ]]; then
        local saved
        saved="$(om_um_file_get "$state/qwen4-strata.env" QWEN4_MODEL_DIR)"
        [[ -n "$saved" ]] && models_dir="$saved"
    fi

    if [[ "$backend" == "llama" ]]; then
        local cur
        cur="$(_env_get MODEL_NAME)"
        OM_UM_CURRENT_LABEL="${cur:-unknown model}"
        [[ -n "$cur" && "$cur" == "$tf" ]] && return 0
        if [[ "$tb" == "llama" ]] && jq -e '.docker != null' >/dev/null 2>&1 <<<"$decision" \
            && [[ "$flavor" == "vulkan" || "$flavor" == "prism_vulkan" ]]; then
            OM_UM_STATUS="switch"; OM_UM_LOCK_COMP="llama"
        else
            OM_UM_STATUS="hint"
        fi
    elif [[ "$backend" == "strata" ]]; then
        local sflavor ip
        sflavor="$(om_um_file_get "$state/strata.env" STRATA_FLAVOR)"
        case "$sflavor" in
            qwen4-*) ;;
            cli-*)   OM_UM_CURRENT_LABEL="the Strata CLI profile"; OM_UM_STATUS="hint"; return 0 ;;
            *)       return 0 ;;   # Flash-Next is opt-in only (--model=flash-next): never nag.
        esac
        ip="$(om_um_file_get "$state/strata.env" QWEN4_PROFILE)"
        OM_UM_CURRENT_LABEL="$(om_um_file_get "$state/strata.env" STRATA_MODEL) $(om_um_file_get "$state/strata.env" STRATA_QUANT) (profile ${ip:-unknown})"
        if [[ "$tb" != "strata" ]]; then
            OM_UM_STATUS="hint"; return 0
        fi
        if [[ "$ip" != "$tp" ]]; then
            OM_UM_STATUS="switch"; OM_UM_LOCK_COMP="strata"
        else
            # Same row: is the draft layer the row asks for (--mtp on) missing?
            local cfg
            cfg="$(om_um_file_get "$state/qwen4-strata.env" QWEN4_STRATA_CONFIG)"
            if jq -e '.strata_setup_args | index("--mtp") as $i | $i != null and .[$i + 1] == "on"' >/dev/null 2>&1 <<<"$decision" \
                && [[ -n "$cfg" && -f "$cfg" ]] \
                && [[ -z "$(jq -r '.qwen4_mtp // empty' "$cfg" 2>/dev/null)" ]]; then
                OM_UM_STATUS="switch"; OM_UM_KIND="draft"; OM_UM_LOCK_COMP="strata"
                OM_UM_KEY="$tp|draft"
            else
                return 0
            fi
        fi
    else
        return 0
    fi

    # Download size: the shards not already on disk at their full size.
    local need=0 i n name bytes have
    n="$(jq -r '.model_shards | length' <<<"$decision")"
    for ((i = 0; i < n; i++)); do
        name="$(jq -r ".model_shards[$i].name" <<<"$decision")"
        bytes="$(jq -r ".model_shards[$i].bytes // 0" <<<"$decision")"
        have="$(stat -c%s "$models_dir/$name" 2>/dev/null || echo 0)"
        [[ "$have" == "$bytes" ]] || need=$((need + bytes))
    done
    # The byte counts are the shard sizes in scripts/qwen4-profiles.json (quants),
    # which qwen4.sh also checks every download against.
    OM_UM_DOWNLOAD_SIZE="$(awk -v b="$need" 'BEGIN { printf "%.1f GiB", b / 1073741824 }')"
    if [[ "$OM_UM_KIND" == "draft" ]]; then
        OM_UM_DOWNLOAD_SIZE="$OM_UM_DRAFT_SIZE"
    fi

    if [[ "$OM_UM_STATUS" == "switch" ]] && vp_box_locked "$OM_UM_LOCK_COMP"; then
        OM_UM_STATUS="locked"
    fi
    return 0
}

# One line for `openmono upgrade --check` (empty when nothing changed).
om_um_check_line() {
    case "$OM_UM_STATUS" in
        switch)
            if [[ "$OM_UM_KIND" == "draft" ]]; then
                printf "    %-14s draft layer available for %s (~%s download; run: openmono upgrade --switch-model)\n" model "$OM_UM_TARGET_PROFILE" "$OM_UM_DOWNLOAD_SIZE"
            else
                printf "    %-14s new default available: %s (~%s download; run: openmono upgrade --switch-model)\n" model "$OM_UM_TARGET_LABEL" "$OM_UM_DOWNLOAD_SIZE"
            fi ;;
        locked)
            printf "    %-14s new default %s, but %s is locked (see ~/.openmono/versions.json)\n" model "$OM_UM_TARGET_LABEL" "$OM_UM_LOCK_COMP" ;;
        hint)
            printf "    %-14s fresh setup would install %s (re-run: openmono setup)\n" model "$OM_UM_TARGET_LABEL" ;;
    esac
}

# ── 2. prompt ────────────────────────────────────────────────────────────────
om_um_declined_file() { printf '%s/upgrade-model-declined' "$(om_um_state_dir)"; }

om_um_hint() {
    if [[ "$OM_UM_KIND" == "draft" ]]; then
        info "Keeping the current setup (no draft layer). Add it later: openmono upgrade --switch-model"
    else
        info "Keeping ${OM_UM_CURRENT_LABEL}. New default for this hardware: ${OM_UM_TARGET_LABEL}. Switch later: openmono upgrade --switch-model"
    fi
}

om_um_prompt_text() {
    echo ""
    if [[ "$OM_UM_KIND" == "draft" ]]; then
        echo "  The Qwen4 draft layer (MTP) is available for profile ${OM_UM_TARGET_PROFILE}."
        echo "    why:      a fresh 'openmono setup' installs it; it speeds up decoding with"
        echo "              identical output, for about 1 GB more VRAM"
        echo "    download: ~${OM_UM_DOWNLOAD_SIZE}, while the current server keeps running"
        echo "  The server restarts once afterwards and is checked; on a failure the"
        echo "  previous setup is restored."
    else
        echo "  A new default model is available for this hardware."
        echo "    now:      ${OM_UM_CURRENT_LABEL}"
        echo "    new:      ${OM_UM_TARGET_LABEL}"
        echo "    why:      this release makes it the default for this hardware (what a fresh"
        echo "              'openmono setup' installs here)"
        echo "    download: ~${OM_UM_DOWNLOAD_SIZE}, while the current server keeps running"
        echo "  Image, model and config then switch together with one restart, and the"
        echo "  server is checked; on a failure the previous setup is restored."
    fi
}

# om_um_choose <switch_flag true|false>
# 0 = switch (download next), 1 = keep the current model.
om_um_choose() {
    local flag="${1:-false}" ans declined
    case "$OM_UM_STATUS" in
        switch) ;;
        hint)
            info "Fresh setup would now install ${OM_UM_TARGET_LABEL} on this hardware; upgrade does not change the inference backend. To switch, re-run: openmono setup"
            return 1 ;;
        locked)
            info "New default for this hardware: ${OM_UM_TARGET_LABEL}. ${OM_UM_LOCK_COMP} is locked in ~/.openmono/versions.json, so upgrade will not switch it. Unlock it (status \"latest\"), then run: openmono upgrade --switch-model"
            return 1 ;;
        *) return 1 ;;
    esac
    if [[ "$flag" == "true" ]]; then
        info "--switch-model: switching to ${OM_UM_TARGET_LABEL}."
        return 0
    fi
    declined="$(cat "$(om_um_declined_file)" 2>/dev/null || true)"
    if [[ -n "$declined" && "$declined" == "$OM_UM_KEY" ]]; then
        om_um_hint
        return 1
    fi
    if ! om_um_interactive; then
        om_um_hint
        return 1
    fi
    om_um_prompt_text
    if [[ "$OM_UM_KIND" == "draft" ]]; then
        printf "  Add the draft layer now? [y/N]: "
    else
        printf "  Switch to the new model now? [y/N]: "
    fi
    read -r ans || ans=""
    case "$ans" in
        [Yy]|[Yy][Ee][Ss]) return 0 ;;
    esac
    mkdir -p "$(om_um_state_dir)"
    printf '%s\n' "$OM_UM_KEY" > "$(om_um_declined_file)" 2>/dev/null || true
    om_um_hint
    return 1
}

# ── 3. download ──────────────────────────────────────────────────────────────
# The state files setup's prepare path writes. Snapshotted before it runs.
om_um_state_files() {
    local state cfg
    state="$(om_um_state_dir)"
    printf '%s\n' "$state/qwen4-server.json" "$state/qwen4.env" "$state/strata.env" "$state/qwen4-strata.env"
    cfg="$(om_um_file_get "$state/qwen4-strata.env" QWEN4_STRATA_CONFIG)"
    [[ -n "$cfg" ]] && printf '%s\n' "$cfg"
    return 0
}

# Runs qwen4.sh prepare for the planned row (weights; for Strata rows also
# Strata's setup with the draft layer and the server config). settings.json is
# staged in a copy and only installed by the swap. 0 = ready to swap.
OM_UM_STAGED_SETTINGS=""
om_um_prepare() {
    local settings staged state files f rc=0 rendered
    state="$(om_um_state_dir)"
    settings="$(om_um_settings)"
    om_um_snapshot_reset
    mapfile -t files < <(om_um_state_files)
    om_um_snapshot_add "$settings" "${files[@]}" || { warn "Could not back up the state files; keeping the current model."; return 1; }
    staged="$settings.upgrade-new"
    if [[ -f "$settings" ]]; then cp -p "$settings" "$staged"; else echo '{}' > "$staged"; fi
    chmod 0600 "$staged" 2>/dev/null || true
    OM_UM_STAGED_SETTINGS="$staged"
    info "Downloading ${OM_UM_TARGET_LABEL} (~${OM_UM_DOWNLOAD_SIZE}). The current server keeps running."
    local -a envs=(OPENMONO_SETTINGS_FILE="$staged" AMD_IGPU_MODE="$(_env_get AMD_IGPU_MODE)")
    if [[ "$OM_UM_TARGET_BACKEND" == "llama" ]]; then
        # The llama.cpp container mounts <repo>/models, where setup downloads too.
        envs+=(QWEN4_MODEL_DIR="$REPO_DIR/models")
    fi
    env "${envs[@]}" bash "$(om_um_qwen4_sh)" prepare || rc=$?
    if [[ "$rc" == "0" ]]; then
        rendered="$(jq -r '.profile_id // empty' "$state/qwen4-server.json" 2>/dev/null || true)"
        if [[ "$rendered" != "$OM_UM_TARGET_PROFILE" ]]; then
            warn "Prepare rendered profile '${rendered:-none}', not ${OM_UM_TARGET_PROFILE}."
            rc=1
        fi
    fi
    if [[ "$rc" != "0" ]]; then
        om_um_snapshot_restore
        rm -f "$staged"; OM_UM_STAGED_SETTINGS=""
        warn "The download or prepare step failed; nothing was switched and ${OM_UM_CURRENT_LABEL} stays in use."
        warn "Partial downloads resume next time. Retry: openmono upgrade --switch-model"
        return 1
    fi
    ok "Downloaded and prepared ${OM_UM_TARGET_LABEL}."
    return 0
}

# Install the staged settings.json with the model keys the swap needs.
# $1 = jq filter applied on top (may be ".").
om_um_install_settings() {
    local filter="${1:-.}" settings tmp
    shift || true
    settings="$(om_um_settings)"
    [[ -n "$OM_UM_STAGED_SETTINGS" && -f "$OM_UM_STAGED_SETTINGS" ]] || return 0
    tmp="$OM_UM_STAGED_SETTINGS.tmp"
    jq "$@" "$filter" "$OM_UM_STAGED_SETTINGS" > "$tmp" || { rm -f "$tmp"; return 1; }
    mv "$tmp" "$settings"
    chmod 0600 "$settings" 2>/dev/null || true
    rm -f "$OM_UM_STAGED_SETTINGS"; OM_UM_STAGED_SETTINGS=""
}

om_um_discard_staged() {
    [[ -n "$OM_UM_STAGED_SETTINGS" ]] && rm -f "$OM_UM_STAGED_SETTINGS"
    OM_UM_STAGED_SETTINGS=""
}

om_um_report_backups() {
    local b
    b="$(om_um_snapshot_backups | tr '\n' ' ')"
    [[ -n "$b" ]] && info "Backups: $b"
    return 0
}

# ── 4-6. swap, verify, rollback ──────────────────────────────────────────────
om_um_recreate_llama() {
    command -v _llama_key_prepare >/dev/null 2>&1 && _llama_key_prepare
    (cd "$DOCKER_DIR" && docker compose up -d --force-recreate llama-server >/dev/null 2>&1)
}

# om_um_llama_rollback <reason>: put back the snapshot (override, docker/.env
# with the previous LLAMA_IMAGE, settings) and restart once more.
om_um_llama_rollback() {
    err "$1 Rolling back to the previous image and config."
    om_um_snapshot_restore
    om_um_discard_staged
    om_um_recreate_llama || true
    if om_um_verify_inference "$(om_um_port)" "$(_env_get MODEL_ALIAS)"; then
        warn "Rolled back: llama-server is healthy on the previous setup."
    else
        err "Rolled back, but the previous setup does not pass the health check either. Check: openmono logs"
    fi
    om_um_report_backups
}

# Switch a llama.cpp iGPU box to the prepared Qwen4 row. Returns 0 switched,
# 1 not started (nothing changed; the caller runs the normal refresh),
# 2 rolled back.
om_um_swap_llama() {
    local state img prev env_file override model_file alias ctx slots kvt
    state="$(om_um_state_dir)"
    env_file="$DOCKER_DIR/.env"; override="$(om_um_override)"
    img="$(vp_effective_image llama_vulkan llama)"
    [[ -n "$img" ]] || { om_um_snapshot_restore; om_um_discard_staged; warn "No llama_vulkan image pin; keeping the current model."; return 1; }
    prev="$(docker ps -a --filter "name=llama-server" --format '{{.Image}}' 2>/dev/null | head -1 || true)"
    om_um_snapshot_add "$env_file" "$override"
    info "Pulling $img for ${OM_UM_TARGET_LABEL}..."
    if ! (cd "$DOCKER_DIR" && docker pull "$img" >/dev/null 2>&1); then
        om_um_snapshot_restore; om_um_discard_staged
        warn "Pull of $img failed; nothing was switched. Retry: openmono upgrade --switch-model"
        return 1
    fi
    model_file="$(jq -r '.model_file' "$state/qwen4-server.json")"
    alias="$(jq -r '.model_name // "Qwen4-35B-A3B"' "$state/qwen4-server.json")"
    ctx="$(jq -r '.server.context // 131072' "$state/qwen4-server.json")"
    slots="$(jq -r '.parallel_slots // 1' "$state/qwen4-server.json")"
    kvt="$(jq -r '.server.kv // "q8_0"' "$state/qwen4-server.json")"
    info "Switching ${OM_UM_CURRENT_LABEL} (${prev:-no container}) → ${OM_UM_TARGET_LABEL} ($img)"
    # Image + model + config in one step: override, docker/.env (with the row's
    # context and KV type, so earlier tuning cannot override it), settings.json.
    if ! (
        # shellcheck disable=SC1090
        eval "$(cat "$state/qwen4.env")"
        QWEN4_LLAMA=1
        _VULKAN_IMAGE="$img"; _CTX="$ctx"
        OVERRIDE_FILE="$override"; DOCKER_ENV_FILE="$env_file"
        om_llama_write_vulkan_override
    ); then
        om_um_llama_rollback "Writing the new override failed."
        return 2
    fi
    local kv
    for kv in "MODEL_NAME=$model_file" "MODEL_ALIAS=$alias" "MODEL_MMPROJ=" "CTX_SIZE=$ctx" \
              "INFERENCE_PARALLEL=$slots" "OPENMONO_VISION_ENABLED=0" "LLAMA_IMAGE=$img" \
              "KV_CACHE_K=$kvt" "KV_CACHE_V=$kvt"; do
        om_um_env_set "$env_file" "${kv%%=*}" "${kv#*=}"
    done
    om_um_install_settings '.inference = (.inference // {})
        | .inference.model_name = $m | .inference.model_alias = $a | .inference.mmproj = ""
        | .inference.ctx_size = $c | .inference.vision_enabled = false | .inference.parallel_slots = $s' \
        --arg m "$model_file" --arg a "$alias" --argjson c "$ctx" --argjson s "$slots" \
        || { om_um_llama_rollback "Updating settings.json failed."; return 2; }
    if ! om_um_recreate_llama; then
        om_um_llama_rollback "llama-server did not start with ${OM_UM_TARGET_LABEL}."
        return 2
    fi
    if ! om_um_verify_inference "$(om_um_port)" "$alias"; then
        om_um_llama_rollback "llama-server failed the health check after the switch."
        return 2
    fi
    vp_box_record_installed llama "$img"
    rm -f "$(om_um_declined_file)"
    ok "Switched to ${OM_UM_TARGET_LABEL}; health check and a one-token completion passed."
    om_um_report_backups
    return 0
}

# docker/.env writer (same shape as the CLI's _env_set, without the key side effect).
om_um_env_set() {
    local file="$1" key="$2" val="$3" tmp
    mkdir -p "$(dirname "$file")"; touch "$file"
    tmp="$file.tmp"
    grep -v "^${key}=" "$file" > "$tmp" 2>/dev/null || true
    printf '%s=%s\n' "$key" "$val" >> "$tmp"
    mv "$tmp" "$file"; chmod 0600 "$file" 2>/dev/null || true
}

om_um_strata_healthy() {
    om_um_curl -sf -m 5 "http://127.0.0.1:${1:-7474}/health" >/dev/null 2>&1
}

om_um_strata_stop()  { bash "$REPO_DIR/scripts/strata.sh" stop >/dev/null 2>&1 || true; }
om_um_strata_start() { bash "$REPO_DIR/scripts/strata.sh" start >/dev/null 2>&1; }
om_um_strata_restart() { om_um_strata_stop; om_um_strata_start; }

# Apply the prepared Strata row (or draft layer): install the staged settings
# and restart once when the server was running. 0 switched, 2 rolled back.
om_um_swap_strata() {
    local port was_running=0 model
    port="$(om_um_file_get "$(om_um_state_dir)/strata.env" INFERENCE_PORT)"
    port="${port:-$(om_um_port)}"
    om_um_strata_healthy "$port" && was_running=1
    om_um_install_settings '.' || { om_um_snapshot_restore; om_um_discard_staged; warn "Updating settings.json failed; nothing was switched."; return 1; }
    if [[ "$was_running" != "1" ]]; then
        ok "Prepared ${OM_UM_TARGET_LABEL}. Strata is not running; it starts with it next time: openmono start"
        rm -f "$(om_um_declined_file)"
        return 0
    fi
    model="$(jq -r '.model_name // empty' "$(om_um_state_dir)/qwen4-server.json" 2>/dev/null || true)"
    info "Restarting Strata on ${OM_UM_TARGET_LABEL}..."
    if om_um_strata_restart && om_um_verify_inference "$port" "$model"; then
        rm -f "$(om_um_declined_file)"
        ok "Strata runs ${OM_UM_TARGET_LABEL}; health check and a one-token completion passed."
        om_um_report_backups
        return 0
    fi
    err "Strata failed the health check on ${OM_UM_TARGET_LABEL}. Rolling back to the previous profile."
    om_um_strata_stop
    om_um_snapshot_restore
    if om_um_strata_start && om_um_verify_inference "$port"; then
        warn "Rolled back: Strata is healthy on the previous profile."
    else
        err "Rolled back, but the previous profile does not pass the health check either. Check: openmono logs"
    fi
    om_um_report_backups
    return 2
}
