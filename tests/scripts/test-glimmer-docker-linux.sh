#!/usr/bin/env bash
# Linux Glimmer in Docker Compose, and the host-native Glimmer snags:
#   - Linux routes Glimmer profiles to the compose llama-server override (image,
#     profile flags, DFlash-2, mmproj on/off, devices, replicas)
#   - openmono start/logs/endpoint rewrite use the container on Linux
#   - host-native 'glimmer.sh logs' follows the log (-f)
#   - 'glimmer.sh stop-host' and uninstall stop a host-native Glimmer llama-server
#   - docker/.llama-api-key is synced from LLAMA_API_KEY in docker/.env
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

T="$(mktemp -d)"
DOCKER_ENV_BAK=none
OVERRIDE_BAK=none
PIDS=()
cleanup() {
    for p in ${PIDS[@]+"${PIDS[@]}"}; do kill "$p" 2>/dev/null || true; done
    [[ -n "${LOGTAIL_PID:-}" ]] && kill "$LOGTAIL_PID" 2>/dev/null
    case "$DOCKER_ENV_BAK" in
        saved) mv "$T/docker.env.bak" "$REPO/docker/.env" ;;
        created) rm -f "$REPO/docker/.env" ;;
    esac
    case "$OVERRIDE_BAK" in
        saved) mv "$T/override.bak" "$REPO/docker/docker-compose.override.yml" ;;
        created) rm -f "$REPO/docker/docker-compose.override.yml" ;;
    esac
    if [[ -f "$T/key.bak" ]]; then cp "$T/key.bak" "$REPO/docker/.llama-api-key"; fi
    rm -rf "$T"
}
trap cleanup EXIT

W="$(jq -r '.artifacts.weights.name' "$REPO/scripts/glimmer-profiles.json")"
DR="$(jq -r '.artifacts.drafter.name' "$REPO/scripts/glimmer-profiles.json")"
MMPROJ="$(jq -r '.artifacts.mmproj.name' "$REPO/scripts/glimmer-profiles.json")"

dec() { echo "{\"profile_id\":\"$1\"}" > "$T/dec-$1.json"; }
dec 24gb-glimmer; dec 7940hs-vulkan; dec 2x32gb
mkdir -p "$T/models"
touch "$T/models/$W" "$T/models/$DR" "$T/models/$MMPROJ"
ovr() {
    local p="$1"; shift
    env "$@" GLIMMER_DECISION_FILE="$T/dec-$p.json" OPENMONO_STATE_DIR="$T/state" \
        OPENMONO_MODELS_DIR="$T/models" OPENMONO_DOCKER_ENV="$T/none.env" \
        bash "$REPO/scripts/glimmer.sh" print-override 2>/dev/null
}
args_of() {
    python3 -c '
import sys, yaml
class L(yaml.SafeLoader):
    pass
L.add_multi_constructor("!", lambda loader, suffix, node: loader.construct_sequence(node) if isinstance(node, yaml.SequenceNode) else loader.construct_scalar(node))
L.add_constructor("tag:yaml.org,2002:int", lambda loader, node: loader.construct_scalar(node))
L.add_constructor("tag:yaml.org,2002:float", lambda loader, node: loader.construct_scalar(node))
L.add_constructor("tag:yaml.org,2002:bool", lambda loader, node: loader.construct_scalar(node))
d = yaml.load(sys.stdin, Loader=L)
svc = d["services"][sys.argv[1]]
print(" ".join(svc.get("command") or []))
' "$1"
}

# ── runtime selection ───────────────────────────────────────────────────────
[[ "$(bash "$REPO/scripts/glimmer.sh" runtime)" == "docker" ]] && ok "runtime: Linux defaults to docker" || bad "runtime: $(bash "$REPO/scripts/glimmer.sh" runtime)"
[[ "$(GLIMMER_RUNTIME=native bash "$REPO/scripts/glimmer.sh" runtime)" == "native" ]] && ok "runtime: GLIMMER_RUNTIME=native selects host-native" || bad "runtime override native"

# ── 24 GB CUDA profile ─────────────────────────────────────────────────────
o="$(ovr 24gb-glimmer)"
echo "$o" > "$T/o-24.yml"
a="$(args_of llama-server <<<"$o")"
grep -q 'image: ${LLAMA_IMAGE:-ghcr.io/ggml-org/llama.cpp:server-cuda-b13559}' <<<"$o" && ok "24gb: CUDA image server-cuda-b13559" || bad "24gb image: $(grep image: <<<"$o")"
missing=""
for want in "--model /models/$W" "--model-draft /models/$DR" "--spec-type draft-dflash2" "--spec-draft-n-max 15" "--host 0.0.0.0" "--port 7474" "-c 131072" "-np 1" "-fa on" "--jinja" "-ctk q8_0" "-ctv q8_0" "--reasoning-effort high" "--mmproj /models/$MMPROJ"; do
    [[ " $a " == *" $want "* ]] || missing="$missing [$want]"
done
[[ -z "$missing" ]] && ok "24gb: command keeps model, drafter, DFlash-2 n 15, 131072 ctx, q8_0 KV, jinja, mmproj" || bad "24gb: missing$missing in: $a"
grep -q 'restart: unless-stopped' <<<"$o" && ok "24gb: restart unless-stopped" || bad "24gb: restart policy"
grep -q 'driver: nvidia' <<<"$o" && ok "24gb: NVIDIA device reservation" || bad "24gb: no nvidia reservation"
grep -q 'LLAMA_ARG_API_KEY_FILE=/run/secrets/llama_api_key' <<<"$o" && ok "24gb: API key from the compose secret file" || bad "24gb: key file env missing"
grep -qE -- '--api-key( |$)' <<<"$o" && bad "24gb: key passed as argv" || ok "24gb: no key in argv"
grep -q "$T/models:/models:ro" <<<"$o" && ok "24gb: custom models directory mounted at /models" || bad "24gb: models mount: $(grep models: <<<"$o")"
python3 -c 'import sys,yaml
class L(yaml.SafeLoader):
    pass
L.add_multi_constructor("!", lambda loader, suffix, node: loader.construct_sequence(node) if isinstance(node, yaml.SequenceNode) else loader.construct_scalar(node))
yaml.load(open(sys.argv[1]), Loader=L)' "$T/o-24.yml" && ok "24gb: override is valid YAML" || bad "24gb: invalid YAML"

o="$(ovr 24gb-glimmer OPENMONO_VISION_ENABLED=0)"; a="$(args_of llama-server <<<"$o")"
[[ " $a " == *" --mmproj "* ]] && bad "24gb: --mmproj with OPENMONO_VISION_ENABLED=0" || ok "24gb: OPENMONO_VISION_ENABLED=0 drops --mmproj in Docker"
o="$(ovr 24gb-glimmer OPENMONO_VISION=off)"; a="$(args_of llama-server <<<"$o")"
[[ " $a " == *" --mmproj "* ]] && bad "24gb: --mmproj with --vision=off" || ok "24gb: --vision=off drops --mmproj in Docker"
o="$(ovr 24gb-glimmer OPENMONO_VISION_ENABLED=1)"; a="$(args_of llama-server <<<"$o")"
[[ " $a " == *" --mmproj /models/$MMPROJ "* ]] && ok "24gb: vision on keeps --mmproj in Docker" || bad "24gb: vision on lost mmproj: $a"

# ── Vulkan APU profile ─────────────────────────────────────────────────────
o="$(ovr 7940hs-vulkan)"; a="$(args_of llama-server <<<"$o")"
grep -q 'server-vulkan-b13559' <<<"$o" && ok "vulkan: image server-vulkan-b13559" || bad "vulkan image"
grep -q '/dev/dri:/dev/dri' <<<"$o" && ok "vulkan: /dev/dri passed through" || bad "vulkan: no /dev/dri"
grep -q 'GGML_VK_ALLOW_GRAPHICS_QUEUE=1' <<<"$o" && ok "vulkan: profile env GGML_VK_ALLOW_GRAPHICS_QUEUE=1" || bad "vulkan env"
[[ " $a " == *" --spec-draft-n-max 7 "* && " $a " == *" -c 32768 "* ]] && ok "vulkan: draft 7, 32768 ctx" || bad "vulkan args: $a"
[[ " $a " == *" -ctk "* ]] && bad "vulkan: unexpected KV quant" || ok "vulkan: f16 KV (no -ctk)"

# ── Volta dual-GPU profile ─────────────────────────────────────────────────
o="$(ovr 2x32gb)"; echo "$o" > "$T/o-volta.yml"
a="$(args_of llama-server <<<"$o")"; a1="$(args_of llama-server-gpu1 <<<"$o")"
grep -q 'server-cuda-b13559' <<<"$o" && ok "volta: CUDA 12 image server-cuda-b13559 (keeps SM70)" || bad "volta image"
[[ " $a " == *" --kv-unified "* && " $a " == *" -ub 2048 "* && " $a " == *" -b 2048 "* && " $a " == *" -np 4 "* && " $a " == *" -c 262144 "* && " $a " == *" --spec-draft-n-max 3 "* ]] \
    && ok "volta: kv-unified, ub/b 2048, 4 slots, 262144 ctx, draft 3" || bad "volta args: $a"
[[ "$a" == "$a1" ]] && ok "volta: GPU 1 replica uses the same command" || bad "volta replica args differ: $a1"
grep -q 'device_ids: \["0"\]' <<<"$o" && grep -q 'device_ids: \["1"\]' <<<"$o" && ok "volta: GPU 0 and GPU 1 pinned per replica" || bad "volta devices"
grep -q ':7484:7474' <<<"$o" && ok "volta: GPU 1 published on port +10 (7484)" || bad "volta gpu1 port"
grep -q 'server-cuda13' <<<"$o" && bad "volta: CUDA 13 image selected" || ok "volta: no CUDA 13 image"
python3 -c 'import sys,yaml
class L(yaml.SafeLoader):
    pass
L.add_multi_constructor("!", lambda loader, suffix, node: loader.construct_sequence(node) if isinstance(node, yaml.SequenceNode) else loader.construct_scalar(node))
yaml.load(open(sys.argv[1]), Loader=L)' "$T/o-volta.yml" && ok "volta: override is valid YAML" || bad "volta: invalid YAML"

# ── docker serve / stop / logs with a stub docker ──────────────────────────
mkdir -p "$T/bin"
cat > "$T/bin/docker" <<'EOF'
#!/bin/sh
echo "docker $*" >> "${DOCKER_STUB_LOG:-/dev/null}"
exit 0
EOF
chmod +x "$T/bin/docker"
if [[ -f "$REPO/docker/.env" ]]; then cp "$REPO/docker/.env" "$T/docker.env.bak"; DOCKER_ENV_BAK=saved; else DOCKER_ENV_BAK=created; fi
if [[ -f "$REPO/docker/docker-compose.override.yml" ]]; then cp "$REPO/docker/docker-compose.override.yml" "$T/override.bak"; OVERRIDE_BAK=saved; else OVERRIDE_BAK=created; fi
cp "$REPO/docker/.llama-api-key" "$T/key.bak"

printf 'INFERENCE_BACKEND=glimmer\nINFERENCE_PORT=7474\nLLAMA_API_KEY=stub-key-one\n' > "$REPO/docker/.env"
printf 'stale-key\n' > "$REPO/docker/.llama-api-key"
: > "$T/docker.log"
PATH="$T/bin:$PATH" DOCKER_STUB_LOG="$T/docker.log" GLIMMER_DECISION_FILE="$T/dec-24gb-glimmer.json" \
    OPENMONO_STATE_DIR="$T/state" OPENMONO_MODELS_DIR="$T/models" \
    timeout 8 bash "$REPO/scripts/glimmer.sh" serve >"$T/serve.out" 2>"$T/serve.err"
grep -q 'compose up -d llama-server' "$T/docker.log" && ok "serve: Linux Glimmer runs docker compose up -d llama-server" || bad "serve docker log: $(cat "$T/docker.log") $(cat "$T/serve.err")"
grep -q 'Muse Glimmer' "$REPO/docker/docker-compose.override.yml" 2>/dev/null && ok "serve: writes the Glimmer compose override" || bad "serve: override not written"
[[ "$(head -1 "$REPO/docker/.llama-api-key")" == "stub-key-one" ]] && ok "serve: docker/.llama-api-key synced from LLAMA_API_KEY" || bad "serve: key file=$(head -1 "$REPO/docker/.llama-api-key")"
: > "$T/docker.log"
PATH="$T/bin:$PATH" DOCKER_STUB_LOG="$T/docker.log" GLIMMER_DECISION_FILE="$T/dec-24gb-glimmer.json" OPENMONO_STATE_DIR="$T/state" \
    bash "$REPO/scripts/glimmer.sh" stop >/dev/null 2>&1
grep -q 'compose stop llama-server' "$T/docker.log" && ok "stop: Linux Glimmer stops the compose llama-server" || bad "stop docker log: $(cat "$T/docker.log")"
: > "$T/docker.log"
PATH="$T/bin:$PATH" DOCKER_STUB_LOG="$T/docker.log" GLIMMER_DECISION_FILE="$T/dec-24gb-glimmer.json" OPENMONO_STATE_DIR="$T/state" \
    timeout 3 bash "$REPO/scripts/glimmer.sh" logs >/dev/null 2>&1
grep -q 'compose logs -f' "$T/docker.log" && ok "logs: Linux Glimmer follows docker compose logs -f" || bad "logs docker log: $(cat "$T/docker.log")"

# ── openmono start on Linux Glimmer uses Docker, not a host process ────────
mkdir -p "$T/ohome/.openmono"
printf '{"inference":{"port":7474,"parallel_slots":1},"llm":{"endpoint":"http://127.0.0.1:7474"}}\n' > "$T/ohome/.openmono/settings.json"
printf 'INFERENCE_BACKEND=glimmer\nINFERENCE_PORT=7474\nINFERENCE_PARALLEL=1\nLLAMA_UPSTREAM=llama-server:7474\nLLAMA_API_KEY=stub-key-two\nGATEWAY_ENABLED=false\n' > "$REPO/docker/.env"
printf 'stale-key\n' > "$REPO/docker/.llama-api-key"
: > "$T/docker.log"
HOME="$T/ohome" PATH="$T/bin:$PATH" DOCKER_STUB_LOG="$T/docker.log" OPENMONO_NATIVE=false GLIMMER_DECISION_FILE="$T/dec-24gb-glimmer.json" \
    OPENMONO_MODELS_DIR="$T/models" timeout 20 bash "$REPO/openmono" start >"$T/ostart.out" 2>&1
grep -q 'compose up -d llama-server' "$T/docker.log" && ok "openmono start: Linux Glimmer starts the Docker llama-server" || bad "openmono start docker log: $(cat "$T/docker.log") | $(tail -5 "$T/ostart.out")"
grep -q 'docker-compose.strata.yml' "$T/docker.log" && bad "openmono start: Linux Glimmer layered the host-upstream compose file" || ok "openmono start: Linux Glimmer does not layer the host-upstream compose file"
[[ "$(sed -n 's/^INFERENCE_BACKEND=//p' "$REPO/docker/.env" | head -1)" == "glimmer" ]] && ok "openmono start: keeps INFERENCE_BACKEND=glimmer" || bad "openmono start changed backend"
[[ "$(head -1 "$REPO/docker/.llama-api-key")" == "stub-key-two" ]] && ok "openmono start: docker/.llama-api-key synced from LLAMA_API_KEY" || bad "openmono start key file=$(head -1 "$REPO/docker/.llama-api-key")"

# Endpoint rewrite on Linux Glimmer reaches the container by service name.
rewrite_src="$(awk '
    /local _ep _host_port _port _path/ {p=1}
    p {print}
    p && /export OPENMONO_ENDPOINT="http:\/\/llama-server:/ {seen=1; next}
    seen && /^[[:space:]]*fi$/ {exit}
' "$REPO/openmono")"
rewrite_linux() {
    eval "$(sed -n '/^_glimmer_docker() {/,/^}/p;/^_glimmer_host_native() {/,/^}/p;/^_host_native_upstream() {/,/^}/p' "$REPO/openmono")"
    _inference_backend() { printf 'glimmer'; }
    _inference_port() { printf '7474'; }
    NATIVE_INFERENCE=false; _OPENMONO_OS=Linux; INFERENCE_PORT=7474
    cfg_endpoint="http://127.0.0.1:7474/v1"
    eval "$rewrite_src"
    printf '%s' "${OPENMONO_ENDPOINT:-}"
}
rewritten="$(rewrite_linux)"
[[ "$rewritten" == "http://llama-server:7474/v1" ]] && ok "openmono agent: Linux Glimmer endpoint is llama-server:7474" || bad "endpoint rewrite got '$rewritten'"

# ── host-native logs follow ────────────────────────────────────────────────
mkdir -p "$T/nstate/logs"
echo "line one" > "$T/nstate/logs/glimmer.log"
GLIMMER_RUNTIME=native OPENMONO_STATE_DIR="$T/nstate" bash "$REPO/scripts/glimmer.sh" logs > "$T/logs.out" 2>&1 &
LOGTAIL_PID=$!
sleep 0.5
echo "line two" >> "$T/nstate/logs/glimmer.log"
sleep 1.5
if kill -0 "$LOGTAIL_PID" 2>/dev/null; then ok "host-native logs: keeps following (does not exit)"; else bad "host-native logs: exited instead of following"; fi
grep -q 'line two' "$T/logs.out" && ok "host-native logs: shows lines appended after start (-f)" || bad "host-native logs output: $(cat "$T/logs.out")"
kill "$LOGTAIL_PID" 2>/dev/null; wait "$LOGTAIL_PID" 2>/dev/null; LOGTAIL_PID=""

# ── stop-host stops host-native Glimmer, leaves other llama-server alone ───
mkdir -p "$T/hstate" "$T/llama.cpp-glimmer-src/build/bin" "$T/other"
printf '#!/bin/sh\nsleep 120\n' > "$T/llama-server"
cp "$T/llama-server" "$T/llama.cpp-glimmer-src/build/bin/llama-server"
cp "$T/llama-server" "$T/other/llama-server"
chmod +x "$T/llama.cpp-glimmer-src/build/bin/llama-server" "$T/other/llama-server"
"$T/llama.cpp-glimmer-src/build/bin/llama-server" --model "$T/models/$W" --host 127.0.0.1 --port 17474 &
GP=$!; PIDS+=("$GP")
"$T/other/llama-server" --model "$T/models/other-model.gguf" &
OP=$!; PIDS+=("$OP")
sleep 0.3
echo "$GP" > "$T/hstate/glimmer.pid"
OPENMONO_STATE_DIR="$T/hstate" bash "$REPO/scripts/glimmer.sh" stop-host >/dev/null 2>&1
sleep 0.5
kill -0 "$GP" 2>/dev/null && bad "stop-host: host-native Glimmer (pid $GP) still running" || ok "stop-host: stops the host-native Glimmer llama-server"
kill -0 "$OP" 2>/dev/null && ok "stop-host: leaves an unrelated llama-server running" || bad "stop-host: killed an unrelated llama-server"
[[ -f "$T/hstate/glimmer.pid" ]] && bad "stop-host: pidfile left behind" || ok "stop-host: removes the pidfile"
OPENMONO_STATE_DIR="$T/hstate" bash "$REPO/scripts/glimmer.sh" stop-host >/dev/null 2>&1 && ok "stop-host: succeeds when nothing runs" || bad "stop-host failed with nothing running"

"$T/llama.cpp-glimmer-src/build/bin/llama-server" --port 17474 &
GP2=$!; PIDS+=("$GP2")
sleep 0.3
OPENMONO_STATE_DIR="$T/hstate" bash "$REPO/scripts/glimmer.sh" stop-host >/dev/null 2>&1
sleep 0.5
kill -0 "$GP2" 2>/dev/null && bad "stop-host: Glimmer process without pidfile still running" || ok "stop-host: finds a host-native Glimmer without a pidfile"

# ── uninstall stops host-native Glimmer even if config is not Glimmer ──────
# Run uninstall from a throwaway copy installed at $HOME/openmono.ai, the location
# uninstall treats as its own clone, so the checkout under test is never removed.
UH="$T/uhome"; mkdir -p "$UH/.openmono" "$UH/openmono.ai"
tar -C "$REPO" --exclude=.git -cf - . | tar -C "$UH/openmono.ai" -xf -
"$T/llama.cpp-glimmer-src/build/bin/llama-server" --model "$T/models/$W" --port 17474 &
GP3=$!; PIDS+=("$GP3")
sleep 0.3
echo "$GP3" > "$UH/.openmono/glimmer.pid"
printf 'INFERENCE_BACKEND=llama\nINFERENCE_PORT=7474\n' > "$REPO/docker/.env"
HOME="$UH" bash "$UH/openmono.ai/scripts/uninstall.sh" --dry-run --yes >"$T/uninst-dry.out" 2>&1
kill -0 "$GP3" 2>/dev/null && ok "uninstall --dry-run leaves the host-native Glimmer running" || bad "dry-run killed the process"
HOME="$UH" bash "$UH/openmono.ai/scripts/uninstall.sh" --yes >"$T/uninst.out" 2>&1
sleep 0.5
kill -0 "$GP3" 2>/dev/null && bad "uninstall: host-native Glimmer still running (backend llama)" || ok "uninstall: stops host-native Glimmer even when the backend is not Glimmer"

echo "passed=$pass failed=$fail"
[[ "$fail" == "0" ]]
