#!/usr/bin/env bash
# Regression tests for the three PR #186 Glimmer blockers:
#   B1 persisted context size (glimmer.sh write-settings key, install.sh backends.json)
#   B2 write-settings must use the active config dir (split ~/.openmono-config layout)
#   B3 custom INFERENCE_PORT must reach glimmer.sh (docker/.env, settings.json, openmono export)
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

T="$(mktemp -d)"
DOCKER_ENV_BAK=0
cleanup() {
    if [[ "$DOCKER_ENV_BAK" == "1" ]]; then mv "$T/docker.env.bak" "$REPO/docker/.env"
    elif [[ "$DOCKER_ENV_BAK" == "created" ]]; then rm -f "$REPO/docker/.env"; fi
    rm -rf "$T"
}
trap cleanup EXIT

DEC="$T/decision-24gb.json"
echo '{"profile_id":"24gb-glimmer","cuda_arch":"86","route":"GLIMMER_24GB"}' > "$DEC"
WANT_CTX="$(jq -r '.profiles[] | select(.id=="24gb-glimmer") | .client.context_size' "$REPO/scripts/glimmer-profiles.json")"

# ── B1 + B2: write-settings ────────────────────────────────────────────────
# Split layout: ~/.openmono-config/settings.json is active, legacy ~/.openmono exists too.
H="$T/h1"; mkdir -p "$H/.openmono-config" "$H/.openmono" "$T/state1"
echo '{"llm":{"model":"old"}}' > "$H/.openmono-config/settings.json"
echo '{"llm":{"model":"legacy"}}' > "$H/.openmono/settings.json"
env -u OPENMONO_SETTINGS_FILE -u INFERENCE_PORT HOME="$H" OPENMONO_STATE_DIR="$T/state1" \
    GLIMMER_DECISION_FILE="$DEC" bash "$REPO/scripts/glimmer.sh" write-settings >/dev/null 2>&1
got="$(jq -r '.inference.ctx_size // empty' "$H/.openmono-config/settings.json")"
[[ "$got" == "$WANT_CTX" ]] && ok "B1 write-settings stores inference.ctx_size=$WANT_CTX" \
    || bad "B1 inference.ctx_size=$got want $WANT_CTX"
got="$(jq -r '.inference.context_size // empty' "$H/.openmono-config/settings.json")"
[[ -z "$got" ]] && ok "B1 write-settings does not write unused inference.context_size" \
    || bad "B1 unused inference.context_size=$got"
[[ "$(jq -r '.llm.model' "$H/.openmono-config/settings.json")" == "Muse Glimmer 1.5 30B" ]] \
    && ok "B2 write-settings updates ~/.openmono-config/settings.json when split layout is in use" \
    || bad "B2 split-layout settings not updated: $(cat "$H/.openmono-config/settings.json")"
[[ "$(jq -r '.llm.model' "$H/.openmono/settings.json")" == "legacy" ]] \
    && ok "B2 write-settings leaves legacy ~/.openmono/settings.json alone" \
    || bad "B2 legacy settings changed: $(cat "$H/.openmono/settings.json")"

# Legacy layout: no ~/.openmono-config/settings.json -> ~/.openmono/settings.json.
H="$T/h2"; mkdir -p "$H/.openmono" "$T/state2"
env -u OPENMONO_SETTINGS_FILE -u INFERENCE_PORT HOME="$H" OPENMONO_STATE_DIR="$T/state2" \
    GLIMMER_DECISION_FILE="$DEC" bash "$REPO/scripts/glimmer.sh" write-settings >/dev/null 2>&1
got="$(jq -r '.inference.ctx_size // empty' "$H/.openmono/settings.json" 2>/dev/null)"
[[ "$got" == "$WANT_CTX" ]] && ok "B2 legacy layout still writes ~/.openmono/settings.json" \
    || bad "B2 legacy layout ctx=$got"

# OPENMONO_SETTINGS_FILE still wins.
H="$T/h3"; mkdir -p "$H/.openmono-config" "$T/state3"
echo '{}' > "$H/.openmono-config/settings.json"
HOME="$H" OPENMONO_STATE_DIR="$T/state3" OPENMONO_SETTINGS_FILE="$T/explicit.json" \
    GLIMMER_DECISION_FILE="$DEC" bash "$REPO/scripts/glimmer.sh" write-settings >/dev/null 2>&1
got="$(jq -r '.inference.ctx_size // empty' "$T/explicit.json" 2>/dev/null)"
[[ "$got" == "$WANT_CTX" && "$(cat "$H/.openmono-config/settings.json")" == "{}" ]] \
    && ok "B2 OPENMONO_SETTINGS_FILE override wins" || bad "B2 override ctx=$got"

# ── B1: install.sh records the Glimmer context in backends.json ─────────────
BLOCK="$T/backend-block.sh"
awk '/^# ── Record this machine.s inference server as the managed local backend/{f=1} f{print} f && /^[[:space:]]*unset _om_dir/{getline; print; exit}' \
    "$REPO/scripts/install.sh" > "$BLOCK"
[[ -s "$BLOCK" ]] && grep -q 'om_bk_ensure_managed' "$BLOCK" \
    && ok "extracted install.sh backend-recording block" || bad "could not extract backend-recording block"

run_block() { # <home> <backend> <tier_profile>
    HOME="$1" OPENMONO_ROLE=full INFERENCE_BACKEND="$2" TIER_PROFILE="$3" MODEL_ALIAS=muse-glimmer-1.5-ud-q4kxl \
    INFERENCE_PORT=7474 CTX_CPU=196608 SCRIPT_DIR="$REPO/scripts" \
    bash -c 'source "$1/scripts/lib/inference-settings.sh"; source "$1/scripts/lib/secrets.sh"; source "$1/scripts/lib/backends.sh"; ok(){ :; }; warn(){ :; }; source "$2"' \
        _ "$REPO" "$BLOCK" >/dev/null 2>&1
}
H="$T/h4"; mkdir -p "$H/.openmono-config"
echo '{"inference":{"ctx_size":131072}}' > "$H/.openmono-config/settings.json"
run_block "$H" glimmer 24gb-glimmer
got="$(jq -r '[.[] | select(type=="object" and .managed=="local")][0].context_size // empty' "$H/.openmono-config/backends.json" 2>/dev/null)"
[[ "$got" == "$WANT_CTX" ]] && ok "B1 install records Glimmer profile context $WANT_CTX in active backends.json" \
    || bad "B1 backends context_size=$got want $WANT_CTX ($(ls "$H/.openmono" "$H/.openmono-config" 2>&1 | tr '\n' ' '))"
[[ ! -f "$H/.openmono/backends.json" ]] && ok "B1 install does not write backends.json to the legacy dir on split layout" \
    || bad "B1 legacy backends.json written"

H="$T/h5"; mkdir -p "$H/.openmono"
run_block "$H" glimmer 7940hs-vulkan
got="$(jq -r '[.[] | select(type=="object" and .managed=="local")][0].context_size // empty' "$H/.openmono/backends.json" 2>/dev/null)"
[[ "$got" == "32768" ]] && ok "B1 install records 7940hs-vulkan Glimmer context 32768" \
    || bad "B1 7940hs backends context_size=$got"

H="$T/h6"; mkdir -p "$H/.openmono"
run_block "$H" llama ""
got="$(jq -r '[.[] | select(type=="object" and .managed=="local")][0].context_size // empty' "$H/.openmono/backends.json" 2>/dev/null)"
[[ "$got" == "196608" ]] && ok "B1 non-Glimmer backend keeps the CTX_CPU default 196608" \
    || bad "B1 llama backends context_size=$got"

# ── B3: glimmer.sh port resolution ─────────────────────────────────────────
H="$T/h7"; mkdir -p "$H/.openmono" "$T/state7"
port_of() { bash "$REPO/scripts/glimmer.sh" status 2>&1 | sed -n 's/.*port \([0-9]*\).*/\1/p' | head -1; }
printf 'INFERENCE_PORT=7599\n' > "$T/custom.env"
got="$(unset INFERENCE_PORT; HOME="$H" OPENMONO_STATE_DIR="$T/state7" OPENMONO_DOCKER_ENV="$T/custom.env" port_of)"
[[ "$got" == "7599" ]] && ok "B3 glimmer.sh reads INFERENCE_PORT from docker/.env" || bad "B3 docker/.env port=$got"
got="$(HOME="$H" OPENMONO_STATE_DIR="$T/state7" OPENMONO_DOCKER_ENV="$T/custom.env" INFERENCE_PORT=7601 port_of)"
[[ "$got" == "7601" ]] && ok "B3 INFERENCE_PORT from the environment wins over docker/.env" || bad "B3 env port=$got"
echo '{"inference":{"port":7602}}' > "$H/.openmono/settings.json"
got="$(unset INFERENCE_PORT; HOME="$H" OPENMONO_STATE_DIR="$T/state7" OPENMONO_DOCKER_ENV="$T/missing.env" port_of)"
[[ "$got" == "7602" ]] && ok "B3 glimmer.sh falls back to settings.json inference.port" || bad "B3 settings port=$got"
rm -f "$H/.openmono/settings.json"
got="$(unset INFERENCE_PORT; HOME="$H" OPENMONO_STATE_DIR="$T/state7" OPENMONO_DOCKER_ENV="$T/missing.env" port_of)"
[[ "$got" == "7474" ]] && ok "B3 glimmer.sh defaults to 7474" || bad "B3 default port=$got"

# openmono exports the applied docker/.env port to glimmer.sh.
if [[ -f "$REPO/docker/.env" ]]; then cp "$REPO/docker/.env" "$T/docker.env.bak"; DOCKER_ENV_BAK=1
else DOCKER_ENV_BAK=created; fi
printf 'INFERENCE_BACKEND=glimmer\nINFERENCE_PORT=7599\n' > "$REPO/docker/.env"
H="$T/h8"; mkdir -p "$H/.openmono"
out="$(env -u INFERENCE_PORT HOME="$H" bash "$REPO/openmono" status 2>&1 || true)"
grep -q 'not running on port 7599' <<<"$out" \
    && ok "B3 openmono passes docker/.env INFERENCE_PORT=7599 to glimmer.sh" \
    || bad "B3 openmono status: $(grep -i 'port' <<<"$out" | head -3 | tr '\n' ' ')"

# ── KFD gfx detection (rocminfo absent, KFD fallback) ───────────────────────
mkdir -p "$T/kfd-apu/0" "$T/kfd-apu/1" "$T/kfd-cpu/0" "$T/kfd-cpu/1" "$T/nopath"
printf 'cpu_cores_count 16\nsimd_count 0\ngfx_target_version 0\n' > "$T/kfd-apu/0/properties"
printf 'simd_count 24\ngfx_target_version 110003\n' > "$T/kfd-apu/1/properties"
printf 'cpu_cores_count 16\ngfx_target_version 0\n' > "$T/kfd-cpu/0/properties"
printf 'simd_count 0\ngfx_target_version 0\n' > "$T/kfd-cpu/1/properties"
for b in bash jq grep head awk sed cat dirname basename tr python3 uname; do src="$(command -v $b)" && ln -sf "$src" "$T/nopath/$b"; done
probe_gfx() { env -u TIER_MOCK -u QWEN4_MOCK -u TIER_MOCK_GFX PATH="$T/nopath" TIER_KFD_NODES="$1" bash "$REPO/scripts/hardware-tier.sh" probe; }
got="$(probe_gfx "$T/kfd-apu" | jq -r '.gfx // empty')"
[[ "$got" == "gfx1103" ]] && ok "KFD gfx_target_version 0 + 110003 detects gfx1103" || bad "KFD APU gfx=$got"
# This host is not the APU, so feed the detected gfx into the decision with APU facts.
dec="$(probe_gfx "$T/kfd-apu" | jq '.amd_igpu=true | .is_apu=true | .amd_igpu_mode=true | .ram_gib=30 | .system_ram_gb=32 | .gpus=[]' \
    | python3 "$REPO/scripts/hardware_tier.py" --profiles "$REPO/scripts/glimmer-profiles.json")"
route="$(jq -r '.route' <<<"$dec")"; prof="$(jq -r '.profile_id' <<<"$dec")"
[[ "$route" == "GLIMMER_APU_VULKAN" && "$prof" == "7940hs-vulkan" ]] \
    && ok "detected gfx1103 routes to GLIMMER_APU_VULKAN / 7940hs-vulkan" || bad "route=$route profile=$prof"
got="$(probe_gfx "$T/kfd-cpu" | jq -c '.gfx')"
[[ "$got" == "null" ]] && ok "KFD nodes with only gfx_target_version 0 give empty gfx (never \"gfx\")" || bad "CPU-only gfx=$got"

# ── CUDA 12.x + GCC 13 AMX header guard ─────────────────────────────────────
AMXENV=(GLIMMER_BUILD_OS=Linux GLIMMER_BUILD_ARCH=x86_64 GLIMMER_NVCC_VERSION=12.4 GLIMMER_GCC_VERSION=13.2)
got="$(env "${AMXENV[@]}" CUDAFLAGS="-Xcompiler -O2" bash "$REPO/scripts/glimmer.sh" print-cudaflags 1)"
[[ "$got" == "-Xcompiler -O2 -D_AMXTILEINTRIN_H_INCLUDED" ]] \
    && ok "CUDA 12.x x86_64 GCC 13 adds AMX guard and keeps existing CUDAFLAGS" || bad "cudaflags=$got"
got="$(env "${AMXENV[@]}" CUDAFLAGS="-D_AMXTILEINTRIN_H_INCLUDED" bash "$REPO/scripts/glimmer.sh" print-cudaflags 1)"
[[ "$got" == "-D_AMXTILEINTRIN_H_INCLUDED" ]] && ok "AMX guard is not duplicated" || bad "dup cudaflags=$got"
got="$(env "${AMXENV[@]}" CUDAFLAGS="-Xcompiler -O2" bash "$REPO/scripts/glimmer.sh" print-cudaflags 0)"
[[ "$got" == "-Xcompiler -O2" ]] && ok "non-CUDA (Vulkan) build leaves CUDAFLAGS unchanged" || bad "vulkan cudaflags=$got"
got="$(env GLIMMER_BUILD_OS=Linux GLIMMER_BUILD_ARCH=x86_64 GLIMMER_NVCC_VERSION=11.8 GLIMMER_GCC_VERSION=13.2 bash "$REPO/scripts/glimmer.sh" print-cudaflags 1)"
[[ -z "$got" ]] && ok "CUDA 11.x does not add the AMX guard" || bad "cuda11 cudaflags=$got"
grep -q 'CUDAFLAGS="$(cuda_flags_with_amx_guard "$cuda")" cmake' "$REPO/scripts/glimmer.sh" \
    && ok "cmd_build passes the guarded CUDAFLAGS to cmake" || bad "cmd_build does not use cuda_flags_with_amx_guard"

echo "passed=$pass failed=$fail"
[[ "$fail" == "0" ]]
