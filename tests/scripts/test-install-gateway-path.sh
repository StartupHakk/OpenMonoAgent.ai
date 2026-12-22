#!/usr/bin/env bash
# Install / gateway / PATH fixes:
#   1. 'openmono setup gateway' exits 0 on Linux without brew; install.sh and
#      'openmono start' enable + start the Caddy gateway when GATEWAY_ENABLED is unset
#   2. install.sh exits non-zero when the Glimmer health check fails
#   3. Docker Glimmer mounts model files symlinked outside MODEL_DIR from their
#      resolved real path, and rejects broken symlinks before starting Docker
#   4. install.sh falls back to ~/.local/bin/openmono; uninstall removes it and
#      skips 'systemctl daemon-reload' when no frpc unit existed
# Everything runs against throwaway copies and stub docker/sudo/systemctl.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SRC="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

T="$(mktemp -d)"
SERVER_PID=""
cleanup() { [[ -n "$SERVER_PID" ]] && kill "$SERVER_PID" 2>/dev/null; rm -rf "$T"; }
trap cleanup EXIT

W="$(jq -r '.artifacts.weights.name' "$SRC/scripts/glimmer-profiles.json")"
DR="$(jq -r '.artifacts.drafter.name' "$SRC/scripts/glimmer-profiles.json")"
MMPROJ="$(jq -r '.artifacts.mmproj.name' "$SRC/scripts/glimmer-profiles.json")"

fresh_copy() { mkdir -p "$1"; tar -C "$SRC" --exclude=.git -cf - . | tar -C "$1" -xf -; }

mkdir -p "$T/bin"
cat > "$T/bin/docker" <<'EOF'
#!/bin/sh
echo "docker $*" >> "${DOCKER_STUB_LOG:-/dev/null}"
exit 0
EOF
chmod +x "$T/bin/docker"

start_health_server() {
python3 - <<'PY' &
import http.server
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        body = b'{"status":"ok"}'
        self.send_response(200); self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def log_message(self, *a): pass
http.server.HTTPServer(("127.0.0.1", 7474), H).serve_forever()
PY
SERVER_PID=$!
sleep 0.5
}
start_health_server

# ── 1a. openmono setup gateway exits 0 ───────────────────────────────────────
R1="$T/r1"; fresh_copy "$R1"
mkdir -p "$T/h1/.openmono"
printf '{"inference":{"port":7474}}\n' > "$T/h1/.openmono/settings.json"
printf 'INFERENCE_BACKEND=glimmer\nINFERENCE_PORT=7474\nLLAMA_API_KEY=stub-key\n' > "$R1/docker/.env"
HOME="$T/h1" PATH="$T/bin:$PATH" DOCKER_STUB_LOG="$T/d1.log" OPENMONO_NATIVE=false \
    timeout 60 bash "$R1/openmono" setup gateway >"$T/gw.out" 2>&1
rc=$?
[[ "$rc" == "0" ]] && ok "setup gateway: exits 0 (rc=$rc)" || bad "setup gateway: rc=$rc: $(tail -3 "$T/gw.out")"
grep -q '^GATEWAY_ENABLED=true' "$R1/docker/.env" && ok "setup gateway: sets GATEWAY_ENABLED=true" || bad "setup gateway: flag: $(cat "$R1/docker/.env")"
grep -q 'compose --profile server up -d caddy' "$T/d1.log" && ok "setup gateway: starts the caddy gateway" || bad "setup gateway docker log: $(cat "$T/d1.log")"
grep -q 'Caddy gateway running' "$T/gw.out" && ok "setup gateway: reaches the success message" || bad "setup gateway output: $(cat "$T/gw.out")"

# ── 1b. openmono start enables the gateway when the flag was never written ──
mkdir -p "$R1/models"; touch "$R1/models/$W" "$R1/models/$DR" "$R1/models/$MMPROJ"
printf 'INFERENCE_BACKEND=glimmer\nINFERENCE_PORT=7474\nLLAMA_API_KEY=stub-key\n' > "$R1/docker/.env"
: > "$T/d1.log"
HOME="$T/h1" PATH="$T/bin:$PATH" DOCKER_STUB_LOG="$T/d1.log" OPENMONO_NATIVE=false \
    timeout 90 bash "$R1/openmono" start >"$T/start.out" 2>&1
rc=$?
grep -q '^GATEWAY_ENABLED=true' "$R1/docker/.env" && ok "openmono start: records GATEWAY_ENABLED=true when unset" || bad "openmono start: env: $(cat "$R1/docker/.env") rc=$rc $(tail -3 "$T/start.out")"
grep -q 'up -d caddy' "$T/d1.log" && ok "openmono start: starts the gateway when GATEWAY_ENABLED was unset" || bad "openmono start docker log: $(cat "$T/d1.log")"
printf 'INFERENCE_BACKEND=glimmer\nINFERENCE_PORT=7474\nLLAMA_API_KEY=stub-key\nGATEWAY_ENABLED=false\n' > "$R1/docker/.env"
: > "$T/d1.log"
HOME="$T/h1" PATH="$T/bin:$PATH" DOCKER_STUB_LOG="$T/d1.log" OPENMONO_NATIVE=false \
    timeout 90 bash "$R1/openmono" start >"$T/start2.out" 2>&1
grep -q '^GATEWAY_ENABLED=false' "$R1/docker/.env" && ! grep -q 'up -d caddy' "$T/d1.log" \
    && ok "openmono start: respects an explicit GATEWAY_ENABLED=false" || bad "openmono start false: $(cat "$R1/docker/.env") $(cat "$T/d1.log")"

# ── 1c / 2. install.sh gateway block and Glimmer health failure ─────────────
R2="$T/r2"; fresh_copy "$R2"
mkdir -p "$T/h2/.openmono" "$R2/models"; touch "$R2/models/$W" "$R2/models/$DR" "$R2/models/$MMPROJ"
awk '/^# ── Step 8: Start inference backend/{f=1} /^# ── Shell integration/{f=0} f' "$R2/scripts/install.sh" > "$T/step8.sh"
[[ -s "$T/step8.sh" ]] && grep -q 'Step 8b' "$T/step8.sh" && ok "extracted install.sh step 8 + gateway block" || bad "could not extract install.sh step 8 block"
cat > "$T/harness.sh" <<EOF
set -euo pipefail
SCRIPT_DIR="$R2/scripts"
INSTALL_DIR="$R2"
source "\$SCRIPT_DIR/lib/log.sh"
source "\$SCRIPT_DIR/lib/llama-key.sh"
source "\$SCRIPT_DIR/lib/inference-settings.sh"
glimmer_runtime() { printf 'docker'; }
next_step() { :; }
OPENMONO_ROLE=full
INFERENCE_BACKEND=glimmer
DOCKER_ENV_FILE="\$INSTALL_DIR/docker/.env"
source "$T/step8.sh"
EOF
printf 'INFERENCE_BACKEND=glimmer\nINFERENCE_PORT=7474\nLLAMA_API_KEY=stub-key\n' > "$R2/docker/.env"
: > "$T/d2.log"
HOME="$T/h2" PATH="$T/bin:$PATH" DOCKER_STUB_LOG="$T/d2.log" OPENMONO_LOG_FILE="$T/inst.log" \
    GLIMMER_HEALTH_TRIES=2 timeout 90 bash "$T/harness.sh" >"$T/inst.out" 2>&1
rc=$?
[[ "$rc" == "0" ]] && ok "install.sh: healthy Glimmer lets step 8 succeed" || bad "install.sh healthy rc=$rc: $(tail -5 "$T/inst.out")"
grep -q '^GATEWAY_ENABLED=true' "$R2/docker/.env" && ok "install.sh: fresh install sets GATEWAY_ENABLED=true" || bad "install.sh gateway flag: $(cat "$R2/docker/.env")"
grep -q 'up -d caddy' "$T/d2.log" && ok "install.sh: fresh install starts the caddy gateway" || bad "install.sh gateway docker log: $(cat "$T/d2.log")"

kill "$SERVER_PID" 2>/dev/null; wait "$SERVER_PID" 2>/dev/null; SERVER_PID=""
printf 'INFERENCE_BACKEND=glimmer\nINFERENCE_PORT=7474\nLLAMA_API_KEY=stub-key\n' > "$R2/docker/.env"
: > "$T/d2.log"
HOME="$T/h2" PATH="$T/bin:$PATH" DOCKER_STUB_LOG="$T/d2.log" OPENMONO_LOG_FILE="$T/inst2.log" \
    GLIMMER_HEALTH_TRIES=1 timeout 90 bash "$T/harness.sh" >"$T/inst2.out" 2>&1
rc=$?
[[ "$rc" != "0" && "$rc" != "124" ]] && ok "install.sh: exits non-zero when Glimmer fails its health check (rc=$rc)" || bad "install.sh unhealthy rc=$rc: $(tail -5 "$T/inst2.out")"
grep -q 'openmono logs' "$T/inst2.out" && ok "install.sh: health failure points to openmono logs" || bad "install.sh unhealthy output: $(tail -5 "$T/inst2.out")"
grep -q 'up -d caddy' "$T/d2.log" && bad "install.sh: started the gateway after a failed health check" || ok "install.sh: gateway not started after a failed health check"

# ── 3. Docker Glimmer symlinks outside MODEL_DIR ────────────────────────────
mkdir -p "$T/models" "$T/ext" "$T/state"
echo '{"profile_id":"7940hs-vulkan"}' > "$T/dec.json"
echo w > "$T/ext/$W"; echo d > "$T/ext/$DR"; echo m > "$T/ext/$MMPROJ"
ln -s "$T/ext/$W" "$T/models/$W"; ln -s "$T/ext/$DR" "$T/models/$DR"; ln -s "../ext/$MMPROJ" "$T/models/$MMPROJ"
ovr() { GLIMMER_DECISION_FILE="$T/dec.json" OPENMONO_STATE_DIR="$T/state" OPENMONO_MODELS_DIR="$T/models" \
    OPENMONO_DOCKER_ENV="$T/none.env" bash "$SRC/scripts/glimmer.sh" print-override 2>"$T/ovr.err"; }
o="$(ovr)"; rc=$?
[[ "$rc" == "0" ]] && ok "symlink: print-override succeeds with external symlinks" || bad "symlink: rc=$rc $(cat "$T/ovr.err")"
miss=""
for n in "$W" "$DR" "$MMPROJ"; do grep -q -- "- \"$T/ext/$n:/models/$n:ro\"" <<<"$o" || miss="$miss $n"; done
[[ -z "$miss" ]] && ok "symlink: weights, drafter and mmproj outside MODEL_DIR mounted from resolved real files" || bad "symlink: missing mounts:$miss in: $(grep -A6 volumes <<<"$o")"
grep -q -- "- \"$T/models:/models:ro\"" <<<"$o" && ok "symlink: MODEL_DIR still mounted at /models" || bad "symlink: models dir mount missing"
rm -f "$T/models/$MMPROJ"; ln -s "$T/ext/nope.gguf" "$T/models/$MMPROJ"
ovr >/dev/null; rc=$?
[[ "$rc" != "0" ]] && grep -q 'broken symlink' "$T/ovr.err" && ok "symlink: broken mmproj symlink rejected with a clear error" || bad "symlink broken: rc=$rc $(cat "$T/ovr.err")"
rm -f "$T/models/$MMPROJ" "$T/models/$DR"
ovr >/dev/null; rc=$?
[[ "$rc" != "0" ]] && grep -q 'No Glimmer drafter' "$T/ovr.err" && ok "symlink: missing drafter rejected before Docker starts" || bad "symlink missing: rc=$rc $(cat "$T/ovr.err")"
touch "$T/models/$DR" "$T/models/$MMPROJ" "$T/models/real-$W"
rm -f "$T/models/$W"; ln -s "real-$W" "$T/models/$W"
o="$(ovr)"
grep -q ":/models/$W:ro" <<<"$o" && bad "symlink: internal relative symlink got an extra mount" || ok "symlink: internal relative symlink needs no extra mount"

# ── 4. PATH fallback and uninstall ─────────────────────────────────────────
R4="$T/h4/openmono.ai"; fresh_copy "$R4"
mkdir -p "$T/h4/.openmono" "$T/bin4"
cat > "$T/bin4/sudo" <<'EOF'
#!/bin/sh
echo "sudo $*" >> "${SUDO_STUB_LOG:-/dev/null}"
exit 1
EOF
cat > "$T/bin4/systemctl" <<'EOF'
#!/bin/sh
echo "systemctl $*" >> "${SUDO_STUB_LOG:-/dev/null}"
exit 0
EOF
chmod +x "$T/bin4/sudo" "$T/bin4/systemctl"
awk '/^# ── Shell integration/{f=1} /^# Installation completed successfully/{f=0} f' "$R4/scripts/install.sh" > "$T/path.sh"
[[ -s "$T/path.sh" ]] && ok "extracted install.sh shell-integration block" || bad "could not extract install.sh shell-integration block"
cat > "$T/path-harness.sh" <<EOF
set -euo pipefail
INSTALL_DIR="$R4"
source "$R4/scripts/lib/log.sh"
source "$T/path.sh"
EOF
: > "$T/sudo.log"
HOME="$T/h4" PATH="$T/bin4:$PATH" SUDO_STUB_LOG="$T/sudo.log" OPENMONO_LOG_FILE="$T/p.log" bash "$T/path-harness.sh" >"$T/path.out" 2>&1
rc=$?
if [[ -w /usr/local/bin ]]; then
    ok "PATH: /usr/local/bin writable here — fallback not exercised"
else
    [[ "$rc" == "0" && "$(readlink "$T/h4/.local/bin/openmono" 2>/dev/null)" == "$R4/openmono" ]] \
        && ok "PATH: install.sh falls back to ~/.local/bin/openmono when /usr/local/bin is not writable" \
        || bad "PATH fallback rc=$rc: $(cat "$T/path.out")"
    grep -q 'sudo .*ln' "$T/sudo.log" && bad "PATH: install tried sudo ln without passwordless sudo" || ok "PATH: no sudo symlink without passwordless sudo"
fi

mkdir -p "$T/h4/.local/bin"
ln -sf "$R4/openmono" "$T/h4/.local/bin/openmono"
: > "$T/sudo.log"
HOME="$T/h4" PATH="$T/bin4:/usr/local/bin:/usr/bin:/bin" SUDO_STUB_LOG="$T/sudo.log" \
    bash "$R4/scripts/uninstall.sh" --yes >"$T/un.out" 2>&1
[[ ! -L "$T/h4/.local/bin/openmono" ]] && ok "uninstall: removes ~/.local/bin/openmono pointing into the install" || bad "uninstall: ~/.local/bin/openmono left: $(tail -5 "$T/un.out")"
if [[ -e /etc/systemd/system/frpc.service ]]; then
    ok "uninstall: frpc unit exists on this host — daemon-reload check skipped"
else
    grep -q 'daemon-reload' "$T/sudo.log" && bad "uninstall: ran systemctl daemon-reload without an frpc unit" || ok "uninstall: no systemctl daemon-reload when no frpc unit existed"
fi
if [[ ! -e /usr/local/bin/openmono && ! -L /usr/local/bin/openmono ]]; then
    grep -q 'sudo rm -f /usr/local/bin/openmono' "$T/sudo.log" && bad "uninstall: sudo rm of absent /usr/local/bin/openmono" || ok "uninstall: no sudo rm when /usr/local/bin/openmono is absent"
else
    ok "uninstall: /usr/local/bin/openmono present on host — absence check skipped"
fi


# ── 5. _resolve_gateway_port reuses port held by our own openmono-gateway ───
# Regression: install.sh starts openmono-gateway on 47480, then openmono setup
# gateway / search / scraper immediately calls _resolve_gateway_port; it must
# recognize our own running container instead of failing "port 47480 in use".
GW_SELF="$T/gw-self"
mkdir -p "$GW_SELF/bin" "$GW_SELF/docker"
printf 'GATEWAY_PORT=47480\n' > "$GW_SELF/docker/.env"
cat > "$GW_SELF/bin/docker" <<'STUB'
#!/usr/bin/env bash
if [[ "$1" == "port" && "$2" == "openmono-gateway" && "$3" == "8080/tcp" ]]; then
    printf '127.0.0.1:47480\n172.17.0.1:47480\n'
    exit 0
fi
exit 0
STUB
chmod +x "$GW_SELF/bin/docker"
gw_port_out="$(
    PATH="$GW_SELF/bin:$PATH"
    REPO_DIR="$SRC"
    DOCKER_DIR="$GW_SELF/docker"
    OM_GATEWAY_PORT_DEFAULT=47480
    OM_GATEWAY_PORT_LEGACY=18474
    source "$SRC/scripts/lib/ports.sh"
    _env_get() { sed -n "s/^${1}=//p" "$DOCKER_DIR/.env" | tail -1; }
    eval "$(sed -n '/^_resolve_gateway_port() {/,/^}/p' "$SRC/openmono")"
    _resolve_gateway_port
)"
[[ "$gw_port_out" == "47480" ]] && ok "gateway-port: reuses 47480 when held by our own openmono-gateway" || bad "gateway-port self-reuse got: $gw_port_out"
if sed -n '/^_resolve_gateway_port() {/,/^}/p' "$SRC/openmono" | grep -q 'qwen4.sh'; then
    bad "gateway-port: _resolve_gateway_port should not invoke qwen4.sh"
else
    ok "gateway-port: _resolve_gateway_port uses scripts/lib/ports.sh (not qwen4.sh)"
fi

grep -q 'full)      TOTAL_STEPS=9 ;;' "$SRC/scripts/install.sh" && ok "install.sh: TOTAL_STEPS=9 for full role (no [9/8])" || bad "install.sh TOTAL_STEPS mismatch"

echo "passed=$pass failed=$fail"
[[ "$fail" == "0" ]]
