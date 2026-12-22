#!/usr/bin/env bash
# Qwen4 on the Ryzen 9 7940HS / Radeon 780M iGPU: which row the selector picks
# (reported RAM x the Vulkan mode picked at setup), the model the installer falls
# back to, and the Docker Vulkan override install.sh writes for the auto row and
# the opt-in Q4_K_XL row (both on the shared llama_vulkan image, no native build).
# Mocked probes only: no GPU, no Docker, no network.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

export QWEN4_MOCK=1 QWEN4_MOCK_GPUS="" QWEN4_MOCK_AMD_IGPU=1 \
    QWEN4_MOCK_CPUFLAGS="avx avx2 fma f16c" QWEN4_MOCK_DISK_ROTATIONAL=0 QWEN4_MOCK_DISK_MBPS=1000
unset OPENMONO_QWEN4_PROFILE QWEN4_PROFILE_OVERRIDE

pick() { # ram mode [profile] -> profile id or "llama"
    AMD_IGPU_MODE="$2" OPENMONO_QWEN4_PROFILE="${3:-}" QWEN4_MOCK_RAM_GIB="$1" \
        bash "$REPO/scripts/qwen4.sh" decide 2>/dev/null | jq -r 'if .use_qwen4 then .profile_id else "llama" end'
}
expect() { # ram mode want [profile]
    local got; got="$(pick "$1" "$2" "${4:-}")"
    [[ "$got" == "$3" ]] && ok "iGPU ${1} GiB, Vulkan mode $2${4:+, --qwen4-profile=$4} -> $3" \
        || bad "iGPU ${1} GiB, Vulkan mode $2${4:+, --qwen4-profile=$4}: got $got, want $3"
}

# December 2026: a 32 GB class 7940HS brick auto-routes to Glimmer, so Qwen4 is not selected.
expect 24 1 llama
expect 27 1 llama
for r in 28 30 64; do expect "$r" 1 llama; done
# Vulkan mode off still leaves Qwen4 unselected on this brick.
for r in 24 28 30 64; do expect "$r" 0 llama; done
# Opt-in Qwen4 rows still work through the flag.
expect 30 1 7940hs-vulkan-iq4 7940hs-vulkan-iq4
expect 30 1 7940hs-vulkan 7940hs-vulkan
expect 64 0 7940hs-vulkan 7940hs-vulkan
# Not a 7940HS: the Vulkan mode alone does not select it.
got="$(AMD_IGPU_MODE=1 QWEN4_MOCK_AMD_IGPU=0 QWEN4_MOCK_RAM_GIB=30 bash "$REPO/scripts/qwen4.sh" decide 2>/dev/null | jq -r '.profile_id')"
[[ "$got" == "llama" ]] && ok "no iGPU detected -> llama" || bad "no iGPU detected: got $got"

# Auto detect on the brick does not select Qwen4. The opt-in IQ4 row still renders.
sh="$(AMD_IGPU_MODE=1 QWEN4_MOCK_RAM_GIB=30 bash "$REPO/scripts/qwen4.sh" detect 2>/dev/null)"
grep -qxF "QWEN4_USE=0" <<<"$sh" && ok "detect: brick auto does not use Qwen4" || bad "detect auto: $sh"
sh="$(AMD_IGPU_MODE=1 OPENMONO_QWEN4_PROFILE=7940hs-vulkan-iq4 QWEN4_MOCK_RAM_GIB=30 bash "$REPO/scripts/qwen4.sh" detect 2>/dev/null)"
for want in "QWEN4_PROFILE=7940hs-vulkan-iq4" "QWEN4_BACKEND=llama" "QWEN4_USE=1" "QWEN4_CONTEXT=131072" \
    "QWEN4_KV=q8_0" "QWEN4_PARALLEL_SLOTS=1" "QWEN4_DOCKER_MIN_BUILD=13119" \
    "QWEN4_MODEL_FILE=Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf" "QWEN4_DOCKER_ENV=GGML_VK_ALLOW_GRAPHICS_QUEUE=1" \
    "QWEN4_PACKAGE=''" "QWEN4_DOCKER_LOAD_MODE=mmap" "STRATA_FLAVOR="; do
    grep -qxF "$want" <<<"$sh" && ok "detect: $want" || bad "detect: missing $want"
done
grep -q "^QWEN4_DOCKER_ARGS='--spec-type draft-mtp --spec-draft-n-max 2 .*--no-mmproj" <<<"$sh" \
    && ok "detect: MTP draft args and no vision" || bad "detect: docker args: $(grep DOCKER_ARGS <<<"$sh")"
grep -q '^QWEN4_LLAMA_NATIVE=' <<<"$sh" && bad "detect still exports QWEN4_LLAMA_NATIVE" || ok "detect: no native llama.cpp flag"
tier="$(TIER_MOCK=1 TIER_MOCK_GPUS="" TIER_MOCK_AMD_IGPU=1 TIER_MOCK_GFX=gfx1103 TIER_MOCK_RAM_GB=32 bash "$REPO/scripts/hardware-tier.sh" decide 2>/dev/null)"
[[ "$(jq -r '.route' <<<"$tier")" == "GLIMMER_APU_VULKAN" ]] && ok "hardware tier routes the 32 GB brick to Glimmer" || bad "hardware tier: $tier"

# The opt-in Q4_K_XL row: same Docker path, one slot by default.
shq="$(AMD_IGPU_MODE=1 OPENMONO_QWEN4_PROFILE=7940hs-vulkan QWEN4_MOCK_RAM_GIB=33 bash "$REPO/scripts/qwen4.sh" detect 2>/dev/null)"
for want in "QWEN4_PROFILE=7940hs-vulkan" "QWEN4_BACKEND=llama" "QWEN4_USE=1" "QWEN4_CONTEXT=65536" "QWEN4_KV=f16" \
    "QWEN4_PARALLEL_SLOTS=1" "QWEN4_DOCKER_MIN_BUILD=13119" "QWEN4_DOCKER_LOAD_MODE=mmap" \
    "QWEN4_MODEL_FILE=Qwen4-35B-A3B-UD-Q4_K_XL-00001-of-00002.gguf" "QWEN4_DOCKER_ENV=GGML_VK_ALLOW_GRAPHICS_QUEUE=1" "QWEN4_PACKAGE=''"; do
    grep -qxF "$want" <<<"$shq" && ok "Q4_K_XL detect: $want" || bad "Q4_K_XL detect: missing $want"
done
grep -q "qwen4-brick" <<<"$shq" && bad "Q4_K_XL reason still points at qwen4-brick.sh" || ok "Q4_K_XL reason has no native-build step"
grep -q 'qwen4-brick' "$REPO/scripts/install.sh" && bad "install.sh still references qwen4-brick.sh" || ok "install.sh does not reference qwen4-brick.sh"

# install.sh passes the Vulkan mode to the detector.
grep -q 'AMD_IGPU_MODE="${AMD_IGPU_MODE:-0}" OPENMONO_QWEN4_PROFILE=' "$REPO/scripts/install.sh" \
    && ok "install.sh passes AMD_IGPU_MODE to qwen4.sh detect" || bad "install.sh does not pass AMD_IGPU_MODE to detect"

# Slots: the default install is one slot for this row (install.sh's slot block, run for real).
slots_after() { # starting PARALLEL_SLOTS -> slots after install.sh's Qwen4 slot rule
    local blk
    blk="$(awk '/# Strata v0.2.26 rejects --parallel together with --batch/{f=1} /om_warn_parallel_slots "\$INFERENCE_BACKEND"/{f=0} f' "$REPO/scripts/install.sh")"
    (
        info(){ :; }; warn(){ :; }; om_persist_parallel_slots(){ :; }
        eval "$(AMD_IGPU_MODE=1 OPENMONO_QWEN4_PROFILE="${2:-7940hs-vulkan-iq4}" QWEN4_MOCK_RAM_GIB=33 bash "$REPO/scripts/qwen4.sh" detect 2>/dev/null)"
        PARALLEL_SLOTS="$1"
        eval "$blk"
        printf '%s' "$PARALLEL_SLOTS"
    )
}
[[ "$(slots_after 1)" == "1" ]] && ok "default install: 1 slot" || bad "default install slots: $(slots_after 1)"
[[ "$(slots_after 3)" == "1" ]] && ok "a larger slot count is brought back to 1" || bad "slot count 3 became $(slots_after 3)"
[[ "$(slots_after 1 7940hs-vulkan)" == "1" ]] && ok "Q4_K_XL row: 1 slot" || bad "Q4_K_XL row slots: $(slots_after 1 7940hs-vulkan)"
[[ "$(slots_after 2 7940hs-vulkan)" == "1" ]] && ok "Q4_K_XL row: 2 slots brought back to 1" || bad "Q4_K_XL row 2 slots became $(slots_after 2 7940hs-vulkan)"

# The pinned Vulkan image is new enough for the row.
pin="$(jq -r '.images.llama_vulkan' "$REPO/versions.json")"
[[ "$pin" == "ghcr.io/ggml-org/llama.cpp:server-vulkan-b13119" ]] && ok "versions.json llama_vulkan pin $pin" || bad "llama_vulkan pin: $pin"

# Model pick: Qwen4 when the row matches, Bonsai otherwise.
auto_pick() { # can_qwen4 -> model id
    (
        # shellcheck source=/dev/null
        source "$REPO/scripts/lib/model-catalog.sh" >/dev/null 2>&1
        MC_PLATFORM=linux GPU_MODE=0 AMD_IGPU_MODE=1 CAN_BONSAI=1 CAN_QWEN4="$1" SLOW_DISK=0 _GPU_TIER=0 TOTAL_MEM=30 mc_auto_pick
    )
}
auto_pick_glimmer() {
    (
        source "$REPO/scripts/lib/model-catalog.sh" >/dev/null 2>&1
        MC_PLATFORM=linux GPU_MODE=0 AMD_IGPU_MODE=1 CAN_BONSAI=1 CAN_QWEN4=0 CAN_GLIMMER=1 SLOW_DISK=0 _GPU_TIER=0 TOTAL_MEM=30 mc_auto_pick
    )
}
[[ "$(auto_pick_glimmer)" == "glimmer" ]] && ok "auto pick on the brick: glimmer" || bad "auto pick on the brick: $(auto_pick_glimmer)"
[[ "$(auto_pick 0)" == "bonsai-pq2" ]] && ok "auto pick without Glimmer or Qwen4: bonsai-pq2" || bad "auto pick without the row: $(auto_pick 0)"

# The Docker Vulkan override install.sh writes for the row (the real block, stubbed around).
# shellcheck disable=SC2034  # the variables are read by the eval'd install.sh block
gen_override() { # <dir> qwen4|stock [profile]
    local tdir="$1" mode="$2" prof="${3:-}" blk
    blk="$(awk '/_VULKAN_IMAGE="\$\(vp_effective_image llama_vulkan llama\)"/{f=1} f{print} /ok "AMD iGPU override written"/{if(f)exit}' "$REPO/scripts/install.sh")"
    (
        info(){ :; }; warn(){ echo "WARN $*" >&2; }; ok(){ :; }; detail(){ :; }; die(){ echo "DIE $*" >&2; exit 1; }
        # The override header's `docker compose` hint must stay text: record any call.
        docker(){ echo "DOCKER_CALLED $*" >&2; }
        # shellcheck source=/dev/null
        source "$REPO/scripts/lib/llama-compose.sh"
        om_llama_api_key_env_lines() { printf '      - LLAMA_ARG_API_KEY_FILE=/run/secrets/llama_api_key\n'; }
        vp_effective_image() { jq -r '.images.llama_vulkan' "$REPO/versions.json"; }
        CTX_VISION=172032; IS_BONSAI=0; MODEL_MMPROJ=""
        OVERRIDE_FILE="$tdir/override.yml"; DOCKER_ENV_FILE="$tdir/.env"
        printf 'LLAMA_IMAGE=ghcr.io/ggml-org/llama.cpp:server-vulkan-b12110\nMODEL_NAME=x\n' > "$DOCKER_ENV_FILE"
        if [[ "$mode" == qwen4 ]]; then
            eval "$(AMD_IGPU_MODE=1 OPENMONO_QWEN4_PROFILE="${prof:-7940hs-vulkan-iq4}" QWEN4_MOCK_RAM_GIB=33 bash "$REPO/scripts/qwen4.sh" detect 2>/dev/null)"
            QWEN4_LLAMA=1
        else
            QWEN4_LLAMA=0; QWEN4_DOCKER_ARGS=""
        fi
        eval "$blk"
    )
}
tdir="$(mktemp -d)"
gen_override "$tdir" qwen4 2>"$tdir/err"
ov="$tdir/override.yml"
python3 -c "import yaml,sys; yaml.safe_load(open(sys.argv[1]))" "$ov" 2>/dev/null && ok "qwen4 override is valid YAML" || bad "qwen4 override is not valid YAML: $(cat "$tdir/err")"
cmd="$(python3 -c "import yaml,sys; print(yaml.safe_load(open(sys.argv[1]))['services']['llama-server']['command'])" "$ov" 2>/dev/null)"
envs="$(python3 -c "import yaml,sys; print('\n'.join(yaml.safe_load(open(sys.argv[1]))['services']['llama-server']['environment']))" "$ov" 2>/dev/null)"
img="$(python3 -c "import yaml,sys; print(yaml.safe_load(open(sys.argv[1]))['services']['llama-server']['image'])" "$ov" 2>/dev/null)"
for want in '--ctx-size ${CTX_SIZE:-131072}' '--cache-type-k ${KV_CACHE_K:-q8_0}' '--parallel ${INFERENCE_PARALLEL:-1}' \
    '--spec-type draft-mtp --spec-draft-n-max 2' '-ot per_layer_token_embd=CPU' '--no-mmproj' '--flash-attn ${LLAMA_FLASH_ATTN:-on}' '--jinja'; do
    [[ "$cmd" == *"$want"* ]] && ok "override command has: $want" || bad "override command lacks: $want"
done
grep -qx 'GGML_VK_ALLOW_GRAPHICS_QUEUE=1' <<<"$envs" && ok "override env has GGML_VK_ALLOW_GRAPHICS_QUEUE=1" || bad "override env: $envs"
[[ "$img" == *server-vulkan-b13119* ]] && ok "override image default b13119" || bad "override image: $img"
grep -qx 'LLAMA_IMAGE=ghcr.io/ggml-org/llama.cpp:server-vulkan-b13119' "$tdir/.env" \
    && ok "an older LLAMA_IMAGE in docker/.env is moved to b13119" || bad "docker/.env LLAMA_IMAGE: $(grep LLAMA_IMAGE "$tdir/.env")"
grep -q WARN "$tdir/err" && bad "unexpected warning: $(cat "$tdir/err")" || ok "no build warning with the pinned image"
grep -q DOCKER_CALLED "$tdir/err" && bad "writing the override ran docker: $(grep DOCKER_CALLED "$tdir/err")" || ok "writing the override runs no docker command"
grep -qxF '# `docker compose up -d llama-server`.' "$ov" && ok "override keeps the docker compose hint as text" || bad "override hint line missing"
# b13119 refuses --no-mmap (llama.cpp b10875 replaced it with --load-mode); the row was measured with mmap + lazy on.
[[ "$cmd" == *'--load-mode ${LLAMA_LOAD_MODE:-mmap}'* && "$cmd" == *'--lazy-mode on'* && "$cmd" != *--no-mmap* ]] \
    && ok "IQ4 override: --load-mode mmap --lazy-mode on, no --no-mmap" || bad "IQ4 override load mode: $cmd"

# The opt-in Q4_K_XL row through the same block.
gen_override "$tdir" qwen4 7940hs-vulkan 2>"$tdir/err"
python3 -c "import yaml,sys; yaml.safe_load(open(sys.argv[1]))" "$ov" 2>/dev/null && ok "Q4_K_XL override is valid YAML" || bad "Q4_K_XL override is not valid YAML: $(cat "$tdir/err")"
cmd="$(python3 -c "import yaml,sys; print(yaml.safe_load(open(sys.argv[1]))['services']['llama-server']['command'])" "$ov" 2>/dev/null)"
envs="$(python3 -c "import yaml,sys; print('\n'.join(yaml.safe_load(open(sys.argv[1]))['services']['llama-server']['environment']))" "$ov" 2>/dev/null)"
img="$(python3 -c "import yaml,sys; print(yaml.safe_load(open(sys.argv[1]))['services']['llama-server']['image'])" "$ov" 2>/dev/null)"
for want in '--ctx-size ${CTX_SIZE:-65536}' '--cache-type-k ${KV_CACHE_K:-f16}' '--cache-type-v ${KV_CACHE_V:-f16}' \
    '--parallel ${INFERENCE_PARALLEL:-1}' '--load-mode ${LLAMA_LOAD_MODE:-mmap}' '--spec-type draft-mtp --spec-draft-n-max 1' \
    '--lazy-mode on' '-ot per_layer_token_embd=CPU' '--no-mmproj' '-cram 2048' '--batch-size ${LLAMA_BATCH:-2048}' '--ubatch-size ${LLAMA_UBATCH:-512}' \
    '--reasoning off' '--flash-attn ${LLAMA_FLASH_ATTN:-on}' '--jinja'; do
    [[ "$cmd" == *"$want"* ]] && ok "Q4_K_XL override has: $want" || bad "Q4_K_XL override lacks: $want"
done
[[ "$cmd" != *--no-mmap* ]] && ok "Q4_K_XL override: no --no-mmap" || bad "Q4_K_XL override still has --no-mmap"
[[ "$(grep -o -- '--cache-type-k' <<<"$cmd" | wc -l)" == "1" ]] && ok "Q4_K_XL override: one --cache-type-k" || bad "Q4_K_XL override repeats --cache-type-k"
# Each flag once (llama.cpp warns "specified multiple times" and keeps the last value).
reps="$(grep -oE -- '(^| )--?[a-z][-a-z]*' <<<"$cmd" | tr -d ' ' | sort | uniq -d | tr '\n' ' ')"
[[ -z "$reps" ]] && ok "Q4_K_XL override: no flag repeated" || bad "Q4_K_XL override repeats: $reps"
grep -qx 'GGML_VK_ALLOW_GRAPHICS_QUEUE=1' <<<"$envs" && ok "Q4_K_XL override env has GGML_VK_ALLOW_GRAPHICS_QUEUE=1" || bad "Q4_K_XL override env: $envs"
[[ "$img" == *server-vulkan-b13119* ]] && ok "Q4_K_XL override image default b13119" || bad "Q4_K_XL override image: $img"
grep -q WARN "$tdir/err" && bad "Q4_K_XL unexpected warning: $(cat "$tdir/err")" || ok "Q4_K_XL: no build warning with the pinned image"
# Stock (non-Qwen4) iGPU override is unchanged: no Qwen4 flags, .env image left alone.
gen_override "$tdir" stock 2>/dev/null
cmd="$(python3 -c "import yaml,sys; print(yaml.safe_load(open(sys.argv[1]))['services']['llama-server']['command'])" "$ov" 2>/dev/null)"
[[ "$cmd" != *draft-mtp* && "$cmd" == *'--ctx-size ${CTX_SIZE:-196608}'* ]] && ok "stock iGPU override has no Qwen4 flags" || bad "stock iGPU override: $cmd"
[[ "$cmd" == *'--load-mode ${LLAMA_LOAD_MODE:-none}'* && "$cmd" != *--no-mmap* && "$cmd" == *'--cache-type-k ${KV_CACHE_K:-q8_0}'* ]] \
    && ok "stock iGPU override on b13119: --load-mode none, q8_0 KV" || bad "stock iGPU override load mode / KV: $cmd"
grep -qx 'LLAMA_IMAGE=ghcr.io/ggml-org/llama.cpp:server-vulkan-b12110' "$tdir/.env" && ok "stock path leaves docker/.env LLAMA_IMAGE alone" || bad "stock path changed LLAMA_IMAGE"
rm -rf "$tdir"

# docker/.env as install.sh writes it after the override (the real blocks): the
# row's context and KV type, even over values an earlier install left behind.
gen_env() { # <dir> <profile> <initial .env text>
    local tdir="$1" prof="$2" init="$3" ovb envb
    ovb="$(awk '/_VULKAN_IMAGE="\$\(vp_effective_image llama_vulkan llama\)"/{f=1} f{print} /ok "AMD iGPU override written"/{if(f)exit}' "$REPO/scripts/install.sh")"
    envb="$(awk '/^if \[ -f "\$DOCKER_ENV_FILE" \]; then/{f=1} f{print} /^# A Qwen4 iGPU row sets its own KV/{g=1} g&&/^fi$/{if(f)exit}' "$REPO/scripts/install.sh")"
    (
        info(){ :; }; warn(){ :; }; ok(){ :; }; detail(){ :; }
        # shellcheck source=/dev/null
        source "$REPO/scripts/lib/llama-compose.sh"
        vp_effective_image() { jq -r '.images.llama_vulkan' "$REPO/versions.json"; }
        CTX_VISION=172032; CTX_CPU=196608; IS_BONSAI=0; MODEL_MMPROJ=""; PARALLEL_SLOTS=1
        OVERRIDE_FILE="$tdir/override.yml"; DOCKER_ENV_FILE="$tdir/.env"
        printf '%b' "$init" > "$DOCKER_ENV_FILE"
        eval "$(AMD_IGPU_MODE=1 OPENMONO_QWEN4_PROFILE="$prof" QWEN4_MOCK_RAM_GIB=30 bash "$REPO/scripts/qwen4.sh" detect 2>/dev/null)"
        QWEN4_LLAMA=1; MODEL_NAME="$QWEN4_MODEL_FILE"; MODEL_ALIAS=x
        eval "$ovb"; eval "$envb"
    )
}
tdir="$(mktemp -d)"
envs_of() { grep -E '^(CTX_SIZE|KV_CACHE_K|KV_CACHE_V)=' "$tdir/.env" | sort | tr '\n' ' '; }
gen_env "$tdir" 7940hs-vulkan ""
[[ "$(envs_of)" == "CTX_SIZE=65536 KV_CACHE_K=f16 KV_CACHE_V=f16 " ]] && ok "--qwen4-profile=7940hs-vulkan: docker/.env CTX_SIZE 65536, f16 KV" || bad "Q4_K_XL docker/.env: $(envs_of)"
gen_env "$tdir" 7940hs-vulkan 'CTX_SIZE=131072\nKV_CACHE_K=q8_0\nKV_CACHE_V=q8_0\n'
[[ "$(envs_of)" == "CTX_SIZE=65536 KV_CACHE_K=f16 KV_CACHE_V=f16 " ]] && ok "7940hs-vulkan over an earlier IQ4 docker/.env: 65536, f16" || bad "Q4_K_XL over stale .env: $(envs_of)"
gen_env "$tdir" 7940hs-vulkan-iq4 'KV_CACHE_K=f16\n'
[[ "$(envs_of)" == "CTX_SIZE=131072 KV_CACHE_K=q8_0 KV_CACHE_V=q8_0 " ]] && ok "opt-in IQ4 row: docker/.env CTX_SIZE 131072, q8_0 KV" || bad "IQ4 docker/.env: $(envs_of)"
rm -rf "$tdir"

echo "$pass passed, $fail failed"
[[ "$fail" -eq 0 ]]
