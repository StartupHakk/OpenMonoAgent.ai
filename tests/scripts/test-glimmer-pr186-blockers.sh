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
grep -qE '(not running|not healthy) on port 7599' <<<"$out" \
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

# ── Glimmer vision (mmproj) ────────────────────────────────────────────────
MMPROJ="$(jq -r '.artifacts.mmproj.name' "$REPO/scripts/glimmer-profiles.json")"
MMPROJ_SHA="$(jq -r '.artifacts.mmproj.sha256' "$REPO/scripts/glimmer-profiles.json")"
[[ "$MMPROJ" == "mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf" && "$MMPROJ_SHA" == "117d56155de6e58119cc05d29ec1a7a9870c27430ec519648c3323bd3179a629" ]] \
    && ok "vision: profiles pin the Q4_K_M mmproj and its sha256" || bad "vision: mmproj=$MMPROJ sha=$MMPROJ_SHA"
HV="$T/hv"; mkdir -p "$HV/.openmono" "$T/mv" "$T/sv" "$T/fakebin"
# curl stub: writes a small file and records the requested URL.
cat > "$T/fakebin/curl" <<'EOF'
#!/usr/bin/env bash
out=""; url=""
while [[ $# -gt 0 ]]; do case "$1" in -o) out="$2"; shift 2 ;; -*) shift ;; *) url="$1"; shift ;; esac; done
echo "$url" >> "$CURL_LOG"
printf 'stub:%s' "$(basename "$url")" > "$out"
EOF
chmod +x "$T/fakebin/curl"
vrun() { # env overrides... -- args
    env -u OPENMONO_VISION_ENABLED -u OPENMONO_VISION HOME="$HV" OPENMONO_STATE_DIR="$T/sv" \
        OPENMONO_MODELS_DIR="$T/mv" OPENMONO_DOCKER_ENV="$T/none.env" GLIMMER_DECISION_FILE="$DEC" "$@"
}
for prof in 24gb-glimmer 7940hs-vulkan 2x32gb; do
    echo "{\"profile_id\":\"$prof\"}" > "$T/dec-$prof.json"
    out="$(vrun GLIMMER_DECISION_FILE="$T/dec-$prof.json" bash "$REPO/scripts/glimmer.sh" print-cmd 2>/dev/null)"
    grep -q -- "--mmproj $T/mv/$MMPROJ" <<<"$out" && ok "vision: print-cmd adds --mmproj for $prof by default" \
        || bad "vision: $prof print-cmd: $out"
done
out="$(vrun bash "$REPO/scripts/glimmer.sh" print-cmd --no-vision 2>/dev/null)"
grep -q -- '--mmproj' <<<"$out" && bad "vision: --no-vision still printed --mmproj" || ok "vision: --no-vision drops --mmproj"
out="$(vrun OPENMONO_VISION_ENABLED=0 bash "$REPO/scripts/glimmer.sh" print-cmd 2>/dev/null)"
grep -q -- '--mmproj' <<<"$out" && bad "vision: OPENMONO_VISION_ENABLED=0 still printed --mmproj" || ok "vision: OPENMONO_VISION_ENABLED=0 drops --mmproj"
out="$(vrun OPENMONO_VISION=off bash "$REPO/scripts/glimmer.sh" print-cmd 2>/dev/null)"
grep -q -- '--mmproj' <<<"$out" && bad "vision: OPENMONO_VISION=off still printed --mmproj" || ok "vision: OPENMONO_VISION=off (--vision=off) drops --mmproj"
printf 'OPENMONO_VISION_ENABLED=0\n' > "$T/vision-off.env"
out="$(vrun OPENMONO_DOCKER_ENV="$T/vision-off.env" bash "$REPO/scripts/glimmer.sh" print-cmd 2>/dev/null)"
grep -q -- '--mmproj' <<<"$out" && bad "vision: docker/.env OPENMONO_VISION_ENABLED=0 ignored" || ok "vision: docker/.env OPENMONO_VISION_ENABLED=0 drops --mmproj"
out="$(vrun OPENMONO_DOCKER_ENV="$T/vision-off.env" OPENMONO_VISION_ENABLED=1 bash "$REPO/scripts/glimmer.sh" print-cmd 2>/dev/null)"
grep -q -- '--mmproj' <<<"$out" && ok "vision: OPENMONO_VISION_ENABLED=1 in the environment wins over docker/.env 0" \
    || bad "vision: env 1 did not override docker/.env 0: $out"

# serve: --mmproj only when the projector file is present; missing file warns and starts without it.
# A stub llama-server records its argv; the sha256 check is stubbed so tiny placeholder files count as present.
printf '#!/bin/sh\nprintf "%%s\\n" "$@" > "$GLIMMER_ARGV_LOG"\n' > "$T/llama-server"; chmod +x "$T/llama-server"
REAL_SHA="$(command -v sha256sum)"
cat > "$T/fakebin/sha256sum" <<EOF
#!/usr/bin/env bash
case "\$(cat "\$1")" in
    stub-ok-*) f="\$(cat "\$1")"; jq -r --arg n "\${f#stub-ok-}" '.artifacts[] | objects | select(.name==\$n) | .sha256' "$REPO/scripts/glimmer-profiles.json"; exit 0 ;;
esac
exec "$REAL_SHA" "\$@"
EOF
chmod +x "$T/fakebin/sha256sum"
W="$(jq -r '.artifacts.weights.name' "$REPO/scripts/glimmer-profiles.json")"; DR="$(jq -r '.artifacts.drafter.name' "$REPO/scripts/glimmer-profiles.json")"
touch "$T/mv/$W" "$T/mv/$DR"
serve_once() { rm -f "$T/argv.log"; vrun GLIMMER_RUNTIME=native "$@" GLIMMER_ARGV_LOG="$T/argv.log" GLIMMER_LLAMA_BINARY="$T/llama-server" \
    timeout 60 bash "$REPO/scripts/glimmer.sh" serve --foreground >"$T/serve.out" 2>"$T/serve.err"; tr '\n' ' ' < "$T/argv.log" 2>/dev/null; }
rm -f "$T/mv/$MMPROJ"
got="$(serve_once)"
if grep -q -- '--mmproj' <<<"$got"; then bad "vision: serve passed --mmproj with no projector file: $got"
elif [[ -z "$got" ]]; then bad "vision: stub server did not run: $(cat "$T/serve.err")"
elif grep -q 'Vision projector missing' "$T/serve.err"; then ok "vision: serve without the projector file warns and omits --mmproj"
else bad "vision: no missing-projector warning: $(cat "$T/serve.err")"; fi
touch "$T/mv/$MMPROJ"
got="$(serve_once)"
grep -q -- "--mmproj $T/mv/$MMPROJ" <<<"$got" && ok "vision: serve passes --mmproj when the projector file is present" || bad "vision: serve args: $got"
got="$(serve_once OPENMONO_VISION_ENABLED=0)"
grep -q -- '--mmproj' <<<"$got" && bad "vision: serve passed --mmproj with vision off" || ok "vision: serve omits --mmproj with OPENMONO_VISION_ENABLED=0"

# fetch: downloads the projector when vision is on, skips it when off; sha mismatch is rejected.
rm -f "$T"/mv/*; : > "$T/curl.log"
vrun PATH="$T/fakebin:$PATH" CURL_LOG="$T/curl.log" bash "$REPO/scripts/glimmer.sh" fetch >/dev/null 2>&1
grep -q "/resolve/.*/$W$" "$T/curl.log" && ok "vision: fetch stub reached the weights download" || bad "vision: fetch URLs: $(cat "$T/curl.log")"
# Placeholder files named so the stub sha256sum reports the pinned hash.
for n in "$W" "$DR" "$MMPROJ"; do printf 'stub-ok-%s' "$n" > "$T/mv/$n"; done
: > "$T/curl.log"
vrun PATH="$T/fakebin:$PATH" CURL_LOG="$T/curl.log" bash "$REPO/scripts/glimmer.sh" fetch >/dev/null 2>&1
[[ ! -s "$T/curl.log" ]] && ok "vision: fetch keeps files whose sha256 matches (weights, drafter, mmproj)" || bad "vision: refetch: $(cat "$T/curl.log")"
printf 'corrupt' > "$T/mv/$MMPROJ"; : > "$T/curl.log"
vrun PATH="$T/fakebin:$PATH" CURL_LOG="$T/curl.log" bash "$REPO/scripts/glimmer.sh" fetch >/dev/null 2>&1
grep -q "/$MMPROJ$" "$T/curl.log" && ok "vision: fetch re-downloads an mmproj whose sha256 does not match" || bad "vision: corrupt mmproj kept: $(cat "$T/curl.log")"
[[ -f "$T/mv/$MMPROJ" ]] && bad "vision: stub mmproj with wrong sha256 was kept" || ok "vision: fetch rejects an mmproj whose sha256 does not match"
rm -f "$T/mv/$MMPROJ"; : > "$T/curl.log"
vrun OPENMONO_VISION_ENABLED=0 PATH="$T/fakebin:$PATH" CURL_LOG="$T/curl.log" bash "$REPO/scripts/glimmer.sh" fetch >/dev/null 2>&1
grep -q "/$MMPROJ$" "$T/curl.log" && bad "vision: fetch downloaded mmproj with vision off" || ok "vision: fetch skips the mmproj when vision is off"

# install.sh records the Glimmer vision choice (default on, explicit off honored).
grep -q 'OPENMONO_VISION_ENABLED=%s\\n" "${INFERENCE_PORT:-7474}" "${PARALLEL_SLOTS:-1}" "$_glimmer_upstream" "${_glimmer_vision:-1}"' "$REPO/scripts/install.sh" \
    && ok "vision: install.sh writes the Glimmer OPENMONO_VISION_ENABLED choice (default 1)" \
    || bad "vision: install.sh Glimmer docker/.env vision line not updated"
grep -q 'OPENMONO_VISION_ENABLED=0\\n" "${INFERENCE_PORT:-7474}"' "$REPO/scripts/install.sh" \
    && bad "vision: install.sh still hardcodes Glimmer OPENMONO_VISION_ENABLED=0" \
    || ok "vision: install.sh no longer hardcodes Glimmer vision off"
VB="$T/vision-block.sh"
awk '/^    _glimmer_vision=1$/{f=1} f{print} f && /Vision: off/{c=1} c && /^    fi$/{exit}' "$REPO/scripts/install.sh" > "$VB"
vchoice() { bash -c 'info(){ :; }; source "$1"; printf "%s" "$_glimmer_vision"' _ "$VB" 2>/dev/null; }
got="$( (unset OPENMONO_VISION_ENABLED OPENMONO_VISION; vchoice) )"
[[ "$got" == "1" ]] && ok "vision: install.sh defaults Glimmer vision on" || bad "vision: default choice=$got"
got="$(OPENMONO_VISION_ENABLED=0 vchoice)"
[[ "$got" == "0" ]] && ok "vision: install.sh honors OPENMONO_VISION_ENABLED=0 for Glimmer" || bad "vision: env0 choice=$got"
got="$( (unset OPENMONO_VISION_ENABLED; OPENMONO_VISION=off vchoice) )"
[[ "$got" == "0" ]] && ok "vision: install.sh honors --vision=off for Glimmer" || bad "vision: vision=off choice=$got"

echo "passed=$pass failed=$fail"
[[ "$fail" == "0" ]]
