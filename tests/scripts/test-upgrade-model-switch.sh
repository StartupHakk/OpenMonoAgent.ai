#!/usr/bin/env bash
# openmono upgrade: the new-default-model check. Selection (the real
# scripts/qwen4.sh decide on mocked hardware) → prompt → download → one-step
# swap → health check → rollback, plus the health check + rollback after an
# ordinary llama-server image refresh. docker, curl and the download are stubs;
# no container, network or GPU is touched.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok_()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad()  { echo "FAIL - $*"; fail=$((fail + 1)); }
check() { if eval "$2"; then ok_ "$1"; else bad "$1"; fi; }

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
BONSAI="Ternary-Bonsai-2-27B-PQ2_0.gguf"
PRISM="startuphakk/prism-llama.cpp_vulkan:latest"
STOCK="$(jq -r '.images.llama_vulkan' "$REPO/versions.json")"
IQ4="Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf"

# ── stubs on PATH: docker and curl ───────────────────────────────────────────
mkdir -p "$T/bin"
cat > "$T/bin/docker" <<'EOF'
#!/usr/bin/env bash
echo "docker $*" >> "$STUB/docker.log"
case "$1" in
    ps)    cat "$STUB/running" 2>/dev/null ;;
    pull)  [[ -f "$STUB/pull_fail" ]] && exit 1; exit 0 ;;
    compose)
        if [[ "$*" == *"up -d --force-recreate llama-server"* ]]; then
            # The container now runs what docker/.env (else the override) names.
            img="$(sed -n 's/^LLAMA_IMAGE=//p' "$STUB/docker/.env" | tail -1)"
            [[ -n "$img" ]] || img="$(grep -oE 'LLAMA_IMAGE:-[^}]*' "$STUB/docker/docker-compose.override.yml" | head -1 | cut -d- -f2-)"
            echo "$img" > "$STUB/running"
        fi
        [[ "$*" == *"ps --services"* ]] && echo llama-server
        exit 0 ;;
esac
exit 0
EOF
cat > "$T/bin/curl" <<'EOF'
#!/usr/bin/env bash
# Fails when the server runs a model or image listed in $STUB/unhealthy.
args="$*"
cur="$(sed -n 's/^MODEL_NAME=//p' "$STUB/docker/.env" 2>/dev/null | tail -1) $(cat "$STUB/running" 2>/dev/null)"
if [[ -f "$STUB/unhealthy" ]]; then
    while IFS= read -r bad; do
        [[ -n "$bad" && "$cur" == *"$bad"* ]] && exit 22
    done < "$STUB/unhealthy"
fi
echo "curl $args" >> "$STUB/curl.log"
case "$args" in
    */health*)              echo '{"status":"ok"}' ;;
    */v1/chat/completions*) echo '{"choices":[{"message":{"content":"OK"}}]}' ;;
esac
EOF
# The selector stub: decide/detect/render are the real qwen4.sh on mocked
# hardware; prepare renders for real and fakes the download (or fails).
cat > "$T/bin/qwen4-stub.sh" <<EOF
#!/usr/bin/env bash
echo "qwen4 \$*" >> "\$STUB/qwen4.log"
if [[ "\$1" == prepare ]]; then
    if [[ -f "\$STUB/prepare_fail" ]]; then
        bash "$REPO/scripts/qwen4.sh" render >/dev/null 2>&1   # a half-done run
        echo "curl: (56) connection reset" >&2; exit 1
    fi
    bash "$REPO/scripts/qwen4.sh" render >/dev/null || exit 1
    echo "MODEL_DIR=\${QWEN4_MODEL_DIR:-}" >> "\$STUB/qwen4.log"
    exit 0
fi
exec bash "$REPO/scripts/qwen4.sh" "\$@"
EOF
chmod +x "$T/bin/"*

# ── a fresh box per case ─────────────────────────────────────────────────────
# box <name> <ram GiB> <model file> <running image> [extra .env lines]
box() {
    local name="$1" ram="$2" model="$3" img="$4" extra="${5:-}"
    STUB="$T/$name"; export STUB
    rm -rf "$STUB"; mkdir -p "$STUB/docker" "$STUB/state" "$STUB/models"
    REPO_DIR="$STUB"; DOCKER_DIR="$STUB/docker"   # a scratch install dir, never the checkout
    export OPENMONO_STATE_DIR="$STUB/state" OPENMONO_VERSIONS_FILE="$STUB/state/versions.json"
    export OM_UM_QWEN4_SH="$T/bin/qwen4-stub.sh"
    export QWEN4_MOCK=1 QWEN4_MOCK_AMD_IGPU=1 QWEN4_MOCK_GPUS="" QWEN4_MOCK_RAM_GIB="$ram" QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c"
    export OPENMONO_UPGRADE_HEALTH_TIMEOUT=0 OPENMONO_UPGRADE_HEALTH_STEP=0
    printf 'INFERENCE_BACKEND=llama\nINFERENCE_PORT=7474\nMODEL_NAME=%s\nMODEL_ALIAS=%s\nCTX_SIZE=98304\nAMD_IGPU_MODE=1\nGPU_MODE=0\n%s' \
        "$model" "${model%.gguf}" "$extra" > "$STUB/docker/.env"
    cat > "$STUB/docker/docker-compose.override.yml" <<YAML
services:
  llama-server:
    image: \${LLAMA_IMAGE:-$img}
    command: >
      --model /models/\${MODEL_NAME}
      --no-mmap
YAML
    printf '{"llm":{"endpoint":"http://localhost:7474","model":"%s"},"inference":{"model_name":"%s","ctx_size":98304}}\n' \
        "${model%.gguf}" "$model" > "$STUB/state/settings.json"
    echo "$img" > "$STUB/running"
    : > "$STUB/docker.log"; : > "$STUB/curl.log"; : > "$STUB/qwen4.log"
    snap "$name"
}
snap() { (cd "$STUB" && find . -type f | sort | xargs sha256sum) > "$T/$1.before"; }
same_as_before() { # files unchanged and nothing added (backups aside)
    (cd "$STUB" && find . -type f ! -name '*.log' ! -name '*.bak.*' ! -name running ! -name upgrade-model-declined ! -name unhealthy ! -name 'unhealthy.off' ! -name pull_fail ! -name prepare_fail | sort | xargs sha256sum) > "$T/now"
    grep -v -e '\.log$' -e ' ./running$' "$T/$1.before" | diff - "$T/now" >&2
}

PATH="$T/bin:$PATH"
info() { echo "INFO $*"; }; ok() { echo "OK $*"; }; warn() { echo "WARN $*"; }; err() { echo "ERR $*"; }
_env_get() { local l; l="$(grep "^$1=" "$DOCKER_DIR/.env" 2>/dev/null | head -1)"; [[ -n "$l" ]] && printf '%s' "${l#*=}"; return 0; }
_settings_file() { printf '%s/settings.json' "$OPENMONO_STATE_DIR"; }
_llama_key_prepare() { :; }
# shellcheck source=/dev/null
source "$REPO/scripts/lib/versions.sh"
# shellcheck source=/dev/null
source "$REPO/scripts/lib/curl-key.sh"
# shellcheck source=/dev/null
source "$REPO/scripts/lib/llama-compose.sh"
# shellcheck source=/dev/null
source "$REPO/scripts/lib/upgrade-model.sh"

# ── 1. unchanged pick ────────────────────────────────────────────────────────
box unchanged 30 "Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf" "$STOCK"
printf 'INFERENCE_BACKEND=glimmer\nINFERENCE_PORT=7474\nMODEL_NAME=Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf\nAMD_IGPU_MODE=1\n' > "$STUB/docker/.env"
om_um_plan glimmer vulkan; out="$(OPENMONO_UPGRADE_INTERACTIVE=1 om_um_choose false </dev/null)"; rc=$?
check "unchanged (780M already on Glimmer): status unchanged" '[[ "$OM_UM_STATUS" == unchanged ]]'
check "unchanged: no prompt, no output, keep (rc 1)" '[[ $rc -eq 1 && -z "$out" ]]'
box under28 20 "$BONSAI" "$PRISM"
om_um_plan llama prism_vulkan
check "780M under 28 GiB on Bonsai: no Qwen4 row, unchanged" '[[ "$OM_UM_STATUS" == unchanged ]]'
box flash 64 "" "" ; printf 'STRATA_FLAVOR=""\n' > "$STUB/state/strata.env"
QWEN4_MOCK_AMD_IGPU=0 QWEN4_MOCK_GPUS='NVIDIA RTX,24576,8.6' QWEN4_MOCK_CUDA=13.0 om_um_plan strata ""
check "opt-in Flash-Next on Strata: never nagged (unchanged)" '[[ "$OM_UM_STATUS" == unchanged ]]'

# ── 2. changed + terminal + yes: download, one-step swap, one restart ────────
box yes 30 "$BONSAI" "$PRISM"
om_um_plan llama prism_vulkan
check "780M 30 GiB on Bonsai: hint to Glimmer, no backend switch" '[[ "$OM_UM_STATUS" == hint && "$OM_UM_TARGET_PROFILE" == 7940hs-vulkan && "$OM_UM_TARGET_BACKEND" == glimmer ]]'
out="$(OPENMONO_UPGRADE_INTERACTIVE=1 om_um_choose false <<<"y")"; rc=$?
check "Glimmer hint does not switch backends" '[[ $rc -eq 1 ]] && grep -q "re-run: openmono setup" <<<"$out"'
# Opt-in Qwen4 iGPU row still exercises the llama swap path.
export OPENMONO_QWEN4_PROFILE=7940hs-vulkan-iq4
om_um_plan llama prism_vulkan
check "opt-in Qwen4 IQ4 row: switch" '[[ "$OM_UM_STATUS" == switch && "$OM_UM_TARGET_PROFILE" == 7940hs-vulkan-iq4 ]]'
# The two UD-IQ4_XS shards in scripts/qwen4-profiles.json, in GiB.
want_size="$(jq -r '.quants["UD-IQ4_XS"].files | map(.bytes) | add' "$REPO/scripts/qwen4-profiles.json" 2>/dev/null)"
want_size="$(awk -v b="$want_size" 'BEGIN { printf "%.1f GiB", b / 1073741824 }')"
check "download size = the UD-IQ4_XS shard bytes in the profile table ($want_size)" '[[ "$OM_UM_DOWNLOAD_SIZE" == "$want_size" && "$want_size" == "29.8 GiB" ]]'
out="$(OPENMONO_UPGRADE_INTERACTIVE=1 om_um_choose false <<<"y")"; rc=$?
check "terminal yes: switch (rc 0)" '[[ $rc -eq 0 ]]'
for want in "A new default model is available for this hardware." "now:      $BONSAI" \
            "new:      Qwen4-35B-A3B UD-IQ4_XS (profile 7940hs-vulkan-iq4)" "download: ~29.8 GiB" "[y/N]"; do
    check "prompt shows: $want" 'grep -qF -- "$want" <<<"$out"'
done
echo "$out" > "$T/prompt.txt"
om_um_prepare >/dev/null; rc=$?
check "prepare: rc 0, qwen4.sh prepare ran into <install>/models" '[[ $rc -eq 0 ]] && grep -q "^qwen4 prepare" "$STUB/qwen4.log" && grep -qx "MODEL_DIR=$STUB/models" "$STUB/qwen4.log"'
check "prepare: no restart yet (no compose call)" '! grep -q compose "$STUB/docker.log"'
check "prepare: settings.json staged, not installed yet" '[[ -f "$STUB/state/settings.json.upgrade-new" ]] && grep -q "$BONSAI" "$STUB/state/settings.json"'
out="$(om_um_swap_llama)"; rc=$?
check "swap: rc 0" '[[ $rc -eq 0 ]]'
check "swap: docker/.env MODEL_NAME, LLAMA_IMAGE, CTX_SIZE, slots, vision, KV" \
    'grep -qx KV_CACHE_K=q8_0 "$STUB/docker/.env" && grep -qx KV_CACHE_V=q8_0 "$STUB/docker/.env" && grep -qx "MODEL_NAME=$IQ4" "$STUB/docker/.env" && grep -qx "LLAMA_IMAGE=$STOCK" "$STUB/docker/.env" && grep -qx CTX_SIZE=131072 "$STUB/docker/.env" && grep -qx INFERENCE_PARALLEL=1 "$STUB/docker/.env" && grep -qx OPENMONO_VISION_ENABLED=0 "$STUB/docker/.env"'
ov="$STUB/docker/docker-compose.override.yml"
check "swap: override is the setup iGPU override for the row" \
    'grep -qF "image: \${LLAMA_IMAGE:-$STOCK}" "$ov" && grep -qF -- "--spec-type draft-mtp --spec-draft-n-max 2" "$ov" && grep -qF -- "--load-mode \${LLAMA_LOAD_MODE:-mmap}" "$ov" && ! grep -q -- "--no-mmap" "$ov" && grep -q GGML_VK_ALLOW_GRAPHICS_QUEUE=1 "$ov"'
python3 -c "import yaml,sys; yaml.safe_load(open(sys.argv[1]))" "$ov" 2>/dev/null && ok_ "swap: override is valid YAML" || bad "swap: override YAML"
check "swap: settings.json names the new model, profile and context" \
    '[[ "$(jq -r ".inference.model_name, .inference.qwen4_profile, .inference.ctx_size, .llm.model" "$STUB/state/settings.json" | tr "\n" " ")" == "$IQ4 7940hs-vulkan-iq4 131072 Qwen4-35B-A3B " ]] && [[ ! -e "$STUB/state/settings.json.upgrade-new" ]]'
check "swap: one pull, one restart" '[[ "$(grep -c "pull $STOCK" "$STUB/docker.log")" == 1 && "$(grep -c "force-recreate llama-server" "$STUB/docker.log")" == 1 ]]'
check "swap: health + one-token completion checked" 'grep -q "/health" "$STUB/curl.log" && grep -q "max_tokens\":1" "$STUB/curl.log"'
check "swap: llama recorded at the new pin" '[[ "$(jq -r .llama.version "$OPENMONO_VERSIONS_FILE")" == "$STOCK" ]]'
check "swap: .bak copies of docker/.env, the override and settings.json" \
    'ls "$STUB/docker/".env.bak.* "$ov".bak.* "$STUB/state/settings.json".bak.* >/dev/null 2>&1'

# ── 3. changed + terminal + no: nothing changes, remembered ─────────────────
box no 30 "$BONSAI" "$PRISM"
export OPENMONO_QWEN4_PROFILE=7940hs-vulkan-iq4
om_um_plan llama prism_vulkan
out="$(OPENMONO_UPGRADE_INTERACTIVE=1 om_um_choose false <<<"")"; rc=$?
check "terminal Enter (default No): keep (rc 1)" '[[ $rc -eq 1 ]]'
check "no: hint names the switch command" 'grep -q "Switch later: openmono upgrade --switch-model" <<<"$out"'
check "no: answer remembered for this model" '[[ "$(cat "$STUB/state/upgrade-model-declined")" == "7940hs-vulkan-iq4|$IQ4" ]]'
check "no: no download, no docker call, files untouched" '! grep -q prepare "$STUB/qwen4.log" && [[ ! -s "$STUB/docker.log" ]] && same_as_before no'
out="$(OPENMONO_UPGRADE_INTERACTIVE=1 om_um_choose false <<<"y")"; rc=$?
check "no, next upgrade: not asked again (hint only)" '[[ $rc -eq 1 ]] && ! grep -q "\[y/N\]" <<<"$out" && grep -q "switch-model" <<<"$out"'
om_um_choose true >/dev/null; rc=$?
check "no, then --switch-model: switches anyway" '[[ $rc -eq 0 ]]'

# ── 4. no terminal ───────────────────────────────────────────────────────────
box notty 30 "$BONSAI" "$PRISM"
export OPENMONO_QWEN4_PROFILE=7940hs-vulkan-iq4
om_um_plan llama prism_vulkan
out="$(OPENMONO_UPGRADE_INTERACTIVE=0 om_um_choose false <<<"y")"; rc=$?
check "no terminal: keep (rc 1), never prompts" '[[ $rc -eq 1 ]] && ! grep -q "\[y/N\]" <<<"$out"'
check "no terminal: one-line hint" '[[ "$(grep -c . <<<"$out")" == 1 ]] && grep -q "^INFO Keeping $BONSAI. New default for this hardware: Qwen4-35B-A3B UD-IQ4_XS" <<<"$out"'
check "no terminal: not remembered as declined, nothing changed" '[[ ! -e "$STUB/state/upgrade-model-declined" ]] && same_as_before notty'
out="$(OPENMONO_UPGRADE_INTERACTIVE=0 om_um_choose true </dev/null)"; rc=$?
check "no terminal + --switch-model: switch" '[[ $rc -eq 0 ]] && grep -q -- "--switch-model: switching" <<<"$out"'

# ── 5. download failure leaves everything as it was ─────────────────────────
box dlfail 30 "$BONSAI" "$PRISM"
export OPENMONO_QWEN4_PROFILE=7940hs-vulkan-iq4
touch "$STUB/prepare_fail"
om_um_plan llama prism_vulkan
out="$(om_um_prepare)"; rc=$?
rm -f "$STUB/prepare_fail"
check "download failure: rc 1" '[[ $rc -eq 1 ]]'
check "download failure: says nothing switched" 'grep -q "nothing was switched" <<<"$out"'
check "download failure: state files restored, created ones removed" 'same_as_before dlfail && [[ ! -e "$STUB/state/qwen4-server.json" && ! -e "$STUB/state/settings.json.upgrade-new" ]]'
check "download failure: no docker call" '[[ ! -s "$STUB/docker.log" ]]'

# ── 6. health failure after the switch rolls back ───────────────────────────
box rollback 30 "$BONSAI" "$PRISM"
export OPENMONO_QWEN4_PROFILE=7940hs-vulkan-iq4
echo "$IQ4" > "$STUB/unhealthy"
om_um_plan llama prism_vulkan
om_um_prepare >/dev/null
out="$(om_um_swap_llama)"; rc=$?
check "switch health failure: rc 2 (rolled back)" '[[ $rc -eq 2 ]]'
check "switch health failure: reported" 'grep -q "^ERR llama-server failed the health check after the switch. Rolling back" <<<"$out" && grep -q "Rolled back: llama-server is healthy on the previous setup" <<<"$out"'
check "switch health failure: docker/.env, override, settings.json restored" 'same_as_before rollback'
check "switch health failure: previous image running again" '[[ "$(cat "$STUB/running")" == "$PRISM" ]]'
check "switch health failure: two restarts (new, then previous)" '[[ "$(grep -c "force-recreate llama-server" "$STUB/docker.log")" == 2 ]]'
check "switch health failure: new pin not recorded" '[[ "$(jq -r ".llama.version // empty" "$OPENMONO_VERSIONS_FILE" 2>/dev/null)" != "$STOCK" ]]'
box pullfail 30 "$BONSAI" "$PRISM"; touch "$STUB/pull_fail"
export OPENMONO_QWEN4_PROFILE=7940hs-vulkan-iq4
om_um_plan llama prism_vulkan; om_um_prepare >/dev/null
om_um_swap_llama >/dev/null; rc=$?
check "image pull failure: rc 1, nothing switched, no restart" '[[ $rc -eq 1 ]] && same_as_before pullfail && ! grep -q compose "$STUB/docker.log"'

# The ordinary image refresh (no model change) is checked and rolled back too.
OM="$REPO/openmono"
for fn in _om_upgrade_refresh_llama _om_upgrade_verify_llama _om_upgrade_repair_no_mmap _om_upgrade_set_llama_image_env; do
    eval "$(awk -v n="$fn" '$0 ~ "^"n"\\(\\)"{f=1} f{print} f&&/^}/{exit}' "$OM")"
done
_om_upgrade_llama_flavor() { printf vulkan; }
_om_upgrade_llama_catalog_key() { printf 'llama_%s' "$1"; }
OLD="ghcr.io/ggml-org/llama.cpp:server-vulkan-b12110"
box refresh 20 "Qwen3.6-35B-A3B-UD-Q4_K_XL.gguf" "$OLD" "LLAMA_IMAGE=$OLD"$'\n'
echo "$STOCK" > "$STUB/unhealthy"
out="$(_om_upgrade_refresh_llama)"; rc=$?
check "image refresh health failure: rc 2" '[[ $rc -eq 2 ]]'
check "image refresh health failure: back on the previous image tag" '[[ "$(cat "$STUB/running")" == "$OLD" ]] && grep -qx "LLAMA_IMAGE=$OLD" "$STUB/docker/.env"'
check "image refresh health failure: override restored (the --no-mmap repair undone)" 'same_as_before refresh'
check "image refresh health failure: reported" 'grep -q "^ERR llama-server failed the health check after the update" <<<"$out"'
box refreshok 20 "Qwen3.6-35B-A3B-UD-Q4_K_XL.gguf" "$OLD" "LLAMA_IMAGE=$OLD"$'\n'
out="$(_om_upgrade_refresh_llama)"; rc=$?
check "image refresh healthy: rc 0, new image kept" '[[ $rc -eq 0 && "$(cat "$STUB/running")" == "$STOCK" ]] && grep -q "^OK llama-server is healthy" <<<"$out"'
box current 20 "Qwen3.6-35B-A3B-UD-Q4_K_XL.gguf" "$STOCK"
sed -i 's/--no-mmap/--load-mode ${LLAMA_LOAD_MODE:-none}/' "$STUB/docker/docker-compose.override.yml"
(cd "$STUB" && find . -type f | sort | xargs sha256sum) > "$T/current.before"
_om_upgrade_refresh_llama >/dev/null; rc=$?
check "image already current: rc 1, no restart, no backups left" '[[ $rc -eq 1 ]] && ! grep -q compose "$STUB/docker.log" && [[ -z "$(find "$STUB" -name "*.bak.*")" ]]'

# ── 7. locks ─────────────────────────────────────────────────────────────────
box locked 30 "$BONSAI" "$PRISM"
export OPENMONO_QWEN4_PROFILE=7940hs-vulkan-iq4
printf '{"llama":{"version":"%s","status":"pinned"}}\n' "$PRISM" > "$OPENMONO_VERSIONS_FILE"; snap locked
om_um_plan llama prism_vulkan
out="$(OPENMONO_UPGRADE_INTERACTIVE=1 om_um_choose false <<<"y")"; rc=$?
check "llama locked: status locked" '[[ "$OM_UM_STATUS" == locked ]]'
check "llama locked: no prompt, explains the lock" '[[ $rc -eq 1 ]] && ! grep -q "\[y/N\]" <<<"$out" && grep -q "llama is locked in ~/.openmono/versions.json" <<<"$out"'
out="$(om_um_choose true)"; rc=$?
check "llama locked: --switch-model does not override the lock" '[[ $rc -eq 1 ]] && same_as_before locked'

# ── 8. Qwen4 on Strata: missing draft layer, other row, lock ────────────────
strata_box() { # <name> <profile> <config has qwen4_mtp 0|1>
    box "$1" 30 "" ""
    export QWEN4_MOCK_AMD_IGPU=0 QWEN4_MOCK_GPUS='NVIDIA GeForce RTX 3070,8192,8.6' QWEN4_MOCK_CUDA=13.0
    unset OPENMONO_QWEN4_PROFILE
    printf 'INFERENCE_BACKEND=strata\nINFERENCE_PORT=7474\n' > "$STUB/docker/.env"
    printf 'STRATA_FLAVOR="qwen4-0.2.26"\nSTRATA_MODEL="Qwen4-35B-A3B"\nSTRATA_QUANT="UD-Q4_K_XL"\nQWEN4_PROFILE="%s"\n' "$2" > "$STUB/state/strata.env"
    if [[ "$3" == 1 ]]; then echo '{"qwen4_mtp":"/x/mtp"}' > "$STUB/state/strata-q.json"; else echo '{}' > "$STUB/state/strata-q.json"; fi
    printf 'QWEN4_STRATA_CONFIG=%s\nQWEN4_MODEL_DIR=%s\n' "$STUB/state/strata-q.json" "$STUB/models" > "$STUB/state/qwen4-strata.env"
}
strata_box draft 8gb-ram32 0; om_um_plan strata ""
check "Strata 8gb-ram32 without the draft layer: switch (draft)" '[[ "$OM_UM_STATUS" == switch && "$OM_UM_KIND" == draft ]]'
out="$(OPENMONO_UPGRADE_INTERACTIVE=1 om_um_choose false <<<"n")"
check "draft prompt: names the draft layer, size and default No" 'grep -q "The Qwen4 draft layer (MTP) is available for profile 8gb-ram32" <<<"$out" && grep -q "download: ~1.7 GB" <<<"$out" && grep -qF "Add the draft layer now? [y/N]" <<<"$out"'
strata_box drafton 8gb-ram32 1; om_um_plan strata ""
check "Strata 8gb-ram32 with the draft layer: unchanged" '[[ "$OM_UM_STATUS" == unchanged ]]'
strata_box row 8gb-ram64 1; om_um_plan strata ""
check "Strata on another Qwen4 row: switch to 8gb-ram32" '[[ "$OM_UM_STATUS" == switch && "$OM_UM_KIND" == model && "$OM_UM_TARGET_PROFILE" == 8gb-ram32 ]]'
strata_box slock 8gb-ram32 0
printf '{"strata":{"version":"0.2.29","status":"pinned"}}\n' > "$OPENMONO_VERSIONS_FILE"
om_um_plan strata ""
check "strata locked: no draft-layer switch" '[[ "$OM_UM_STATUS" == locked ]]'
# Strata swap: restart once, check, roll back on failure.
strata_box sswap 8gb-ram64 1
om_um_plan strata ""; om_um_prepare >/dev/null
om_um_strata_restart() { echo restart >> "$STUB/docker.log"; }
echo " " > "$STUB/unhealthy"   # the stub server is down (matches any state)
out="$(om_um_swap_strata)"; rc=$?
check "Strata not running: prepared, no restart, rc 0" '[[ $rc -eq 0 ]] && ! grep -q restart "$STUB/docker.log" && grep -q "openmono start" <<<"$out"'
rm -f "$STUB/unhealthy"
strata_box sfail 8gb-ram64 1
om_um_plan strata ""; om_um_prepare >/dev/null
# healthy before, then failing after the restart
om_um_strata_restart() { echo restart >> "$STUB/docker.log"; echo " " > "$STUB/unhealthy"; }
out="$(om_um_swap_strata)"; rc=$?
check "Strata health failure after restart: rc 2, rolled back" '[[ $rc -eq 2 ]] && grep -q "Rolling back to the previous profile" <<<"$out"'
check "Strata rollback: profile files restored" '[[ "$(om_um_file_get "$STUB/state/strata.env" QWEN4_PROFILE)" == 8gb-ram64 ]] && [[ "$(jq -r .inference.ctx_size "$STUB/state/settings.json")" == 98304 ]]'

# ── 9. other changes: a hint, never a cross-backend switch ──────────────────
box cuda 62 "Qwen3.8-27B-Q4_K_M.gguf" "ghcr.io/ggml-org/llama.cpp:server-cuda-b12110" "GPU_MODE=1"$'\n'
sed -i 's/^AMD_IGPU_MODE=1/AMD_IGPU_MODE=0/' "$STUB/docker/.env"
QWEN4_MOCK_AMD_IGPU=0 QWEN4_MOCK_GPUS='NVIDIA RTX,24576,8.6' QWEN4_MOCK_CUDA=13.0 om_um_plan llama cuda
out="$(OPENMONO_UPGRADE_INTERACTIVE=1 om_um_choose false <<<"y")"; rc=$?
check "llama.cpp CUDA 24 GB box, Glimmer now default: hint, no prompt" '[[ "$OM_UM_STATUS" == hint && $rc -eq 1 ]] && ! grep -q "\[y/N\]" <<<"$out" && grep -q "re-run: openmono setup" <<<"$out"'

# ── 10. openmono wiring and order ────────────────────────────────────────────
up="$(awk '/^cmd_upgrade\(\)/{f=1} f{print} f&&/^}/{exit}' "$OM")"
check "upgrade accepts --switch-model" 'grep -q -- "--switch-model)" <<<"$up"'
check "help documents --switch-model and the health check" 'grep -q "switch-model   Switch to the new default model" <<<"$up" && grep -q "one-token completion" <<<"$up"'
order="$(grep -nE 'om_um_plan "\$\(_inference_backend\)"|om_um_choose "\$switch_model" && om_um_prepare|_om_upgrade_refresh_frpc; then|om_um_swap_llama; _um_rc|om_um_swap_strata' <<<"$up" | cut -d: -f1 | tr '\n' ' ')"
check "order: select → prompt+download → components → swap" '[[ "$(wc -w <<<"$order")" == 6 ]] && [[ "$order" == "$(tr " " "\n" <<<"$order" | sed "/^$/d" | sort -n | tr "\n" " ")" ]]'
check "pulled libs re-sourced before the model check" 'awk "/source \"\\\$REPO_DIR\/scripts\/lib\/upgrade-model.sh\"/{s=NR} /om_um_plan \"\\\$\\(_inference_backend/{if(s) f=1} END{exit !f}" <<<"$up"'
check "report lists rolled-back components" 'grep -q "rolled back (failed the health check" <<<"$up"'
check "--check shows the model line" 'grep -q "om_um_check_line" <<<"$up"'

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
