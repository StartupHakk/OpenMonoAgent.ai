#!/usr/bin/env bash
# Glimmer keeps INFERENCE_BACKEND=glimmer through apply_settings. On Linux it
# serves from the Docker llama-server container; with GLIMMER_RUNTIME=native
# (macOS Metal) openmono start/stop/endpoint rewrite treat it like Strata. Also covers dual-replica
# health, CUDA arch selection, and the ROCm/Vulkan process guards.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

T="$(mktemp -d)"
cleanup() {
    if [[ -n "${VULKAN_PID:-}" ]]; then kill "$VULKAN_PID" 2>/dev/null || true; fi
    if [[ -n "${MUSE_PID:-}" ]]; then kill "$MUSE_PID" 2>/dev/null || true; fi
    if [[ -n "${HEALTH0_PID:-}" ]]; then kill "$HEALTH0_PID" 2>/dev/null || true; fi
    if [[ -n "${HEALTH1_PID:-}" ]]; then kill "$HEALTH1_PID" 2>/dev/null || true; fi
    if [[ -f "$T/docker.env.bak" ]]; then
        mv "$T/docker.env.bak" "$REPO/docker/.env"
    elif [[ "${DOCKER_ENV_CREATED:-0}" == "1" ]]; then
        rm -f "$REPO/docker/.env"
    fi
    if [[ -f "$T/glimmer.sh.bak" ]]; then
        mv "$T/glimmer.sh.bak" "$REPO/scripts/glimmer.sh"
    fi
    rm -rf "$T"
}
trap cleanup EXIT

# ── apply_settings preserves INFERENCE_BACKEND=glimmer ───────────────────────
mkdir -p "$T/state" "$T/home/.openmono"
cat > "$T/settings.json" <<'EOF'
{"inference":{"port":7474,"parallel_slots":1},"llm":{"endpoint":"http://127.0.0.1:7474"}}
EOF
cat > "$T/docker.env" <<'EOF'
INFERENCE_BACKEND=glimmer
INFERENCE_PORT=7474
INFERENCE_PARALLEL=1
LLAMA_UPSTREAM=host.docker.internal:7474
LLAMA_API_KEY=test-glimmer-key
GATEWAY_PORT=7480
MODEL_NAME=Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf
EOF
HOME="$T/home" OPENMONO_STATE_DIR="$T/state" OPENMONO_SETTINGS_FILE="$T/settings.json" \
    OPENMONO_DOCKER_ENV="$T/docker.env" bash "$REPO/scripts/apply_settings.sh" --apply --quiet
got_backend="$(sed -n 's/^INFERENCE_BACKEND=//p' "$T/docker.env" | head -1)"
got_upstream="$(sed -n 's/^LLAMA_UPSTREAM=//p' "$T/docker.env" | head -1)"
[[ "$got_backend" == "glimmer" ]] && ok "apply_settings keeps INFERENCE_BACKEND=glimmer" \
    || bad "apply_settings backend=$got_backend"
[[ "$got_upstream" == "llama-server:7474" ]] && ok "apply_settings sets Linux Glimmer LLAMA_UPSTREAM=llama-server:7474 (Docker)" \
    || bad "apply_settings upstream=$got_upstream"
HOME="$T/home" OPENMONO_STATE_DIR="$T/state" OPENMONO_SETTINGS_FILE="$T/settings.json" \
    OPENMONO_DOCKER_ENV="$T/docker.env" GLIMMER_RUNTIME=native bash "$REPO/scripts/apply_settings.sh" --apply --quiet
got_upstream="$(sed -n 's/^LLAMA_UPSTREAM=//p' "$T/docker.env" | head -1)"
[[ "$got_upstream" == "host.docker.internal:7474" ]] && ok "apply_settings keeps host-native Glimmer upstream host.docker.internal:7474" \
    || bad "native apply_settings upstream=$got_upstream"
sed -i 's/^LLAMA_UPSTREAM=.*/LLAMA_UPSTREAM=llama-server:7474/' "$T/docker.env"

# Custom port survives.
jq '.inference.port = 7488' "$T/settings.json" > "$T/settings.json.tmp" && mv "$T/settings.json.tmp" "$T/settings.json"
HOME="$T/home" OPENMONO_STATE_DIR="$T/state" OPENMONO_SETTINGS_FILE="$T/settings.json" \
    OPENMONO_DOCKER_ENV="$T/docker.env" bash "$REPO/scripts/apply_settings.sh" --apply --quiet
got_upstream="$(sed -n 's/^LLAMA_UPSTREAM=//p' "$T/docker.env" | head -1)"
got_backend="$(sed -n 's/^INFERENCE_BACKEND=//p' "$T/docker.env" | head -1)"
[[ "$got_backend" == "glimmer" && "$got_upstream" == "llama-server:7474" ]] \
    && ok "apply_settings keeps glimmer on a custom port" \
    || bad "custom port backend=$got_backend upstream=$got_upstream"

# ── CUDA arch from detected compute capability ──────────────────────────────
cat > "$T/decision-ada.json" <<'EOF'
{"profile_id":"24gb-glimmer","cuda_arch":"89","route":"GLIMMER_24GB"}
EOF
arch_flags="$(GLIMMER_DECISION_FILE="$T/decision-ada.json" bash "$REPO/scripts/glimmer.sh" print-cmake)"
grep -qx -- '-DCMAKE_CUDA_ARCHITECTURES=89' <<<"$arch_flags" \
    && ok "24 GB Ada build uses CUDA arch 89" \
    || bad "Ada cmake flags: $arch_flags"
cat > "$T/decision-unknown.json" <<'EOF'
{"profile_id":"24gb-glimmer","cuda_arch":"","route":"GLIMMER_24GB"}
EOF
arch_flags="$(GLIMMER_DECISION_FILE="$T/decision-unknown.json" bash "$REPO/scripts/glimmer.sh" print-cmake)"
grep -qx -- '-DCMAKE_CUDA_ARCHITECTURES=86' <<<"$arch_flags" \
    && ok "unknown CUDA arch falls back to 86" \
    || bad "fallback cmake flags: $arch_flags"

# ── Dual replica status checks PORT and PORT+10 ─────────────────────────────
mkdir -p "$T/gstate/logs"
python3 -c '
from http.server import BaseHTTPRequestHandler, HTTPServer
import sys
port = int(sys.argv[1])
class H(BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(b"{\"status\":\"ok\"}")
    def log_message(self, *args):
        return
HTTPServer(("127.0.0.1", port), H).serve_forever()
' 17474 >/dev/null 2>&1 &
HEALTH0_PID=$!
python3 -c '
from http.server import BaseHTTPRequestHandler, HTTPServer
import sys
port = int(sys.argv[1])
class H(BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(b"{\"status\":\"ok\"}")
    def log_message(self, *args):
        return
HTTPServer(("127.0.0.1", port), H).serve_forever()
' 17484 >/dev/null 2>&1 &
HEALTH1_PID=$!
sleep 0.3
echo "$HEALTH0_PID" > "$T/gstate/glimmer.pid"
echo "$HEALTH1_PID" > "$T/gstate/glimmer-gpu1.pid"
cat > "$T/decision-volta.json" <<'EOF'
{"profile_id":"2x32gb","cuda_arch":"70","route":"GLIMMER_VOLTA_SM70"}
EOF
status_out="$(GLIMMER_RUNTIME=native OPENMONO_STATE_DIR="$T/gstate" INFERENCE_PORT=17474 GLIMMER_DECISION_FILE="$T/decision-volta.json" \
    bash "$REPO/scripts/glimmer.sh" status 2>&1)"
grep -q 'port 17474' <<<"$status_out" && grep -q 'port 17484' <<<"$status_out" \
    && ok "dual Volta status reports PORT and PORT+10" \
    || bad "dual status: $status_out"
grep -q '"ok"' <<<"$status_out" && ok "dual Volta status reads health on both ports" \
    || bad "dual status health: $status_out"

# ── ROCm guard sees a Vulkan llama-server without the pidfile ───────────────
mkdir -p "$T/bin"
cat > "$T/bin/llama-server" <<'EOF'
#!/bin/sh
sleep 30
EOF
chmod +x "$T/bin/llama-server"
GGML_VK_ALLOW_GRAPHICS_QUEUE=1 "$T/bin/llama-server" >/dev/null 2>&1 &
VULKAN_PID=$!
sleep 0.2
if OPENMONO_STATE_DIR="$T/empty-state" GLIMMER_MOCK_CWSR=0 GLIMMER_MOCK_MES=139 \
    bash "$REPO/scripts/glimmer.sh" rocm-guard >/tmp/glimmer-rocm-nopid.out 2>/tmp/glimmer-rocm-nopid.err; then
    bad "ROCm guard accepted a Vulkan llama-server with no pidfile"
else
    grep -qi 'Vulkan' /tmp/glimmer-rocm-nopid.err \
        && ok "ROCm guard detects Vulkan llama-server without pidfile" \
        || bad "ROCm non-pidfile message: $(cat /tmp/glimmer-rocm-nopid.err)"
fi
kill "$VULKAN_PID" 2>/dev/null || true
wait "$VULKAN_PID" 2>/dev/null || true
VULKAN_PID=""

# ── Vulkan serve refuses when muse-inference is already running ─────────────
cat > "$T/bin/muse-inference" <<'EOF'
#!/bin/sh
sleep 30
EOF
chmod +x "$T/bin/muse-inference"
"$T/bin/muse-inference" serve >/dev/null 2>&1 &
MUSE_PID=$!
sleep 0.2
if GLIMMER_RUNTIME=native OPENMONO_STATE_DIR="$T/empty-state" bash "$REPO/scripts/glimmer.sh" serve >/tmp/glimmer-serve-muse.out 2>/tmp/glimmer-serve-muse.err; then
    bad "Vulkan serve started while muse-inference was running"
else
    grep -qi 'muse-inference' /tmp/glimmer-serve-muse.err \
        && ok "Vulkan serve refuses while muse-inference is running" \
        || bad "serve muse message: $(cat /tmp/glimmer-serve-muse.err)"
fi
kill "$MUSE_PID" 2>/dev/null || true
wait "$MUSE_PID" 2>/dev/null || true
MUSE_PID=""

# ── openmono start/stop/endpoint rewrite ────────────────────────────────────
if [[ -f "$REPO/docker/.env" ]]; then
    cp "$REPO/docker/.env" "$T/docker.env.bak"
else
    DOCKER_ENV_CREATED=1
fi
cp "$REPO/scripts/glimmer.sh" "$T/glimmer.sh.bak"
cat > "$REPO/scripts/glimmer.sh" <<'EOF'
#!/usr/bin/env bash
echo "glimmer.sh $*" >> "${GLIMMER_STUB_LOG:-/tmp/glimmer-stub.log}"
case "${1:-}" in
    serve|start|stop|status) exit 0 ;;
    *) exit 0 ;;
esac
EOF
chmod +x "$REPO/scripts/glimmer.sh"
: > "$T/glimmer-stub.log"
mkdir -p "$T/ohome/.openmono" "$T/obin"
cat > "$T/ohome/.openmono/settings.json" <<'EOF'
{"inference":{"port":7474,"parallel_slots":1},"llm":{"endpoint":"http://127.0.0.1:7474"}}
EOF
cat > "$REPO/docker/.env" <<'EOF'
INFERENCE_BACKEND=glimmer
INFERENCE_PORT=7474
INFERENCE_PARALLEL=1
LLAMA_UPSTREAM=host.docker.internal:7474
LLAMA_API_KEY=test-glimmer-key
GATEWAY_PORT=7480
GATEWAY_ENABLED=false
EOF
cat > "$T/obin/docker" <<'EOF'
#!/bin/sh
echo "docker $*" >> "${DOCKER_STUB_LOG:-/tmp/docker-stub.log}"
if [ "$1" = "info" ]; then exit 0; fi
if [ "$1" = "compose" ]; then
    echo "compose $*" >> "${DOCKER_STUB_LOG:-/tmp/docker-stub.log}"
    exit 0
fi
exit 0
EOF
chmod +x "$T/obin/docker"
: > "$T/docker-stub.log"

HOME="$T/ohome" PATH="$T/obin:$PATH" GLIMMER_STUB_LOG="$T/glimmer-stub.log" DOCKER_STUB_LOG="$T/docker-stub.log" \
    GLIMMER_RUNTIME=native OPENMONO_NATIVE=false bash "$REPO/openmono" start >/tmp/openmono-glimmer-start.out 2>/tmp/openmono-glimmer-start.err
start_rc=$?
got_backend="$(sed -n 's/^INFERENCE_BACKEND=//p' "$REPO/docker/.env" | head -1)"
got_upstream="$(sed -n 's/^LLAMA_UPSTREAM=//p' "$REPO/docker/.env" | head -1)"
[[ "$start_rc" -eq 0 ]] && ok "openmono start exits 0 on glimmer" || bad "openmono start rc=$start_rc $(cat /tmp/openmono-glimmer-start.err)"
[[ "$got_backend" == "glimmer" ]] && ok "openmono start keeps INFERENCE_BACKEND=glimmer" || bad "start backend=$got_backend"
[[ "$got_upstream" == host.docker.internal:* ]] && ok "openmono start keeps host-native upstream" || bad "start upstream=$got_upstream"
grep -q 'glimmer.sh serve' "$T/glimmer-stub.log" && ok "openmono start serves glimmer.sh" || bad "start stub log: $(cat "$T/glimmer-stub.log")"
grep -q 'llama-server' "$T/docker-stub.log" && bad "openmono start touched Docker llama-server" || ok "openmono start does not start Docker llama-server"

HOME="$T/ohome" PATH="$T/obin:$PATH" GLIMMER_STUB_LOG="$T/glimmer-stub.log" DOCKER_STUB_LOG="$T/docker-stub.log" \
    GLIMMER_RUNTIME=native OPENMONO_NATIVE=false bash "$REPO/openmono" stop --llama >/tmp/openmono-glimmer-stop.out 2>/tmp/openmono-glimmer-stop.err
grep -q 'glimmer.sh stop' "$T/glimmer-stub.log" && ok "openmono stop --llama stops glimmer.sh" || bad "stop stub log: $(cat "$T/glimmer-stub.log")"
grep -E 'compose stop .*llama-server|stop llama-server' "$T/docker-stub.log" \
    && bad "openmono stop included Docker llama-server" \
    || ok "openmono stop does not stop Docker llama-server for glimmer"

# Endpoint rewrite: run the same host-native branch openmono uses for the agent.
rewrite_src="$(awk '
    /local _ep _host_port _port _path/ {p=1}
    p {print}
    p && /export OPENMONO_ENDPOINT="http:\/\/llama-server:/ {seen=1; next}
    seen && /^[[:space:]]*fi$/ {exit}
' "$REPO/openmono")"
if [[ -z "$rewrite_src" ]]; then
    bad "could not extract openmono endpoint rewrite"
else
    rewritten="$(
        _inference_backend() { printf 'glimmer'; }
        eval "$(sed -n '/^_glimmer_docker() {/,/^}/p;/^_glimmer_host_native() {/,/^}/p;/^_host_native_upstream() {/,/^}/p' "$REPO/openmono")"
        _OPENMONO_OS=Linux
        _inference_port() { printf '7474'; }
        NATIVE_INFERENCE=false
        GLIMMER_RUNTIME=native
        INFERENCE_PORT=7474
        cfg_endpoint="http://127.0.0.1:7474/v1"
        _rewrite() {
            eval "$rewrite_src" || return 1
        }
        _rewrite || exit 1
        printf '%s' "${OPENMONO_ENDPOINT:-}"
    )"
    [[ "$rewritten" == "http://host.docker.internal:7474/v1" ]] \
        && ok "openmono endpoint rewrite sends glimmer to host.docker.internal" \
        || bad "endpoint rewrite got '$rewritten'"
fi

# Source checks for restart and key rotation.
grep -q 'scripts/glimmer.sh" stop' "$REPO/openmono" && ok "openmono stops glimmer.sh on backend stop" \
    || bad "openmono does not stop glimmer.sh"
grep -q 'Restarting Glimmer with the rotated API key' "$REPO/openmono" \
    && ok "openmono restarts Glimmer on API key rotation" \
    || bad "openmono does not restart Glimmer on key rotation"
grep -q 'backend" == "glimmer"' "$REPO/openmono" && ok "openmono compose layers the host-native override for glimmer" \
    || bad "openmono compose does not treat glimmer as host-native"

echo "$pass passed, $fail failed"
[[ "$fail" -eq 0 ]]
