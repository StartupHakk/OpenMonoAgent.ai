#!/usr/bin/env bash
# scripts/macos/inference.sh native_start_llama: binds loopback by default (overridable)
# and hands the key over with --api-key-file (0600), never inline --api-key.
# Self-contained: a stub server binary records its argv.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
mode() { stat -c '%a' "$1" 2>/dev/null || stat -f '%Lp' "$1"; }

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
export HOME="$T/home"; mkdir -p "$HOME/.openmono" "$T/repo/docker" "$T/inst/models"
echo "LLAMA_API_KEY=test-key-123" > "$T/repo/docker/.env"
touch "$T/inst/models/m.gguf"
cat > "$T/stub-server" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$@" > "$STUB_ARGS"
printf '%s' "${LLAMA_API_KEY-<unset>}" > "$STUB_ARGS.env"
sleep 3
STUB
chmod +x "$T/stub-server"
export STUB_ARGS="$T/args"

info() { :; }; warn() { echo "warn: $*" >&2; }; err() { echo "err: $*" >&2; }
REPO_DIR="$T/repo"
# shellcheck source=../../scripts/macos/inference.sh
source "$REPO/scripts/macos/inference.sh"
sysctl() { echo 4; }

run() {
    rm -f "$STUB_ARGS"
    MODEL_NAME=m.gguf LLAMA_INSTALL_DIR="$T/inst" LLAMA_BINARY="$T/stub-server" LLAMA_CTX_SIZE=4096 \
        LLAMA_NATIVE_PORT=17474 native_start_llama 2>"$T/stderr"
    local rc=$?
    for _ in 1 2 3 4 5 6 7 8 9 10; do [[ -s "$STUB_ARGS" ]] && break; sleep 0.2; done
    return $rc
}

# default: loopback + key file
LLAMA_NATIVE_HOST=""
echo '{"inference":{"model_name":"m.gguf"}}' > "$HOME/.openmono/settings.json"
native_load_config >/dev/null 2>&1
[[ "$LLAMA_NATIVE_HOST" == "127.0.0.1" ]] && ok "default host is 127.0.0.1" || bad "default host ($LLAMA_NATIVE_HOST)"
run; rc=$?
[[ $rc -eq 0 ]] && ok "start ok" || bad "start rc=$rc"
args="$(cat "$STUB_ARGS" 2>/dev/null)"
grep -qx -- "--host" <<<"$args" && [[ "$(grep -A1 -x -- '--host' <<<"$args" | tail -1)" == "127.0.0.1" ]] \
    && ok "--host 127.0.0.1" || bad "--host not loopback"
grep -qx -- "--api-key" <<<"$args" && bad "inline --api-key present" || ok "no inline --api-key"
grep -q "test-key-123" <<<"$args" && bad "key value on the command line" || ok "key value not on the command line"
kf="$(grep -A1 -x -- '--api-key-file' <<<"$args" | tail -1)"
[[ -n "$kf" && -f "$kf" ]] && ok "--api-key-file given" || bad "--api-key-file missing"
[[ -n "$kf" ]] && [[ "$(mode "$kf")" == "600" ]] && ok "key file 0600" || bad "key file mode"
[[ -n "$kf" ]] && [[ "$(tr -d '\n' < "$kf")" == "test-key-123" ]] && ok "key file content" || bad "key file content"
[[ "$kf" != "$HOME/.openmono/"* ]] && ok "key file outside the agent-mounted data dir" || bad "key file under ~/.openmono"

# a LLAMA_API_KEY exported in the caller's shell does not reach llama-server
# (it would be accepted as an extra key next to --api-key-file)
export LLAMA_API_KEY="stray-shell-key"
run
[[ "$(cat "$STUB_ARGS.env" 2>/dev/null)" == "<unset>" ]] && ok "exported LLAMA_API_KEY not inherited by the server" || bad "server env LLAMA_API_KEY=$(cat "$STUB_ARGS.env" 2>/dev/null)"
unset LLAMA_API_KEY

# health/props curls send the key via a curl config on stdin, not argv
mkdir -p "$T/shim"
cat > "$T/shim/curl" <<'SHIM'
#!/usr/bin/env bash
printf '%s\n' "$@" > "$CURL_ARGS"
[[ " $* " == *" -K - "* ]] && cat > "$CURL_ARGS.stdin"
exit 0
SHIM
chmod +x "$T/shim/curl"; export CURL_ARGS="$T/curl-args"
PATH="$T/shim:$PATH" native_inference_curl -sf "http://localhost:17474/health"
grep -q "test-key-123" "$CURL_ARGS" && bad "key on curl argv" || ok "key not on curl argv"
grep -q 'Authorization: Bearer test-key-123' "$CURL_ARGS.stdin" 2>/dev/null && ok "key sent as a header via curl config on stdin" || bad "no auth header via stdin"

# override via settings
echo '{"inference":{"model_name":"m.gguf","host":"0.0.0.0"}}' > "$HOME/.openmono/settings.json"
native_load_config >/dev/null 2>&1
run
[[ "$(grep -A1 -x -- '--host' "$STUB_ARGS" | tail -1)" == "0.0.0.0" ]] && ok "inference.host override honored" || bad "settings override"
grep -q "reachable from other machines" "$T/stderr" && ok "non-loopback bind warns" || bad "no warning for LAN bind"

# override via env
OPENMONO_INFERENCE_HOST=127.0.0.2 native_load_config >/dev/null 2>&1
run
[[ "$(grep -A1 -x -- '--host' "$STUB_ARGS" | tail -1)" == "127.0.0.2" ]] && ok "OPENMONO_INFERENCE_HOST override honored" || bad "env override"

# LAN bind without a key is refused
echo "" > "$T/repo/docker/.env"
LLAMA_NATIVE_HOST=0.0.0.0
run; rc=$?
[[ $rc -ne 0 ]] && ok "LAN bind without a key refused" || bad "LAN bind without a key started"

sleep 3
echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]] || exit 1
