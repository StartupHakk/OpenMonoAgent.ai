#!/usr/bin/env bash
# Strata on Linux: loopback bind + a docker-bridge relay for containers, the API key
# kept out of argv and out of a world-readable file. Self-contained: a copy of
# scripts/ in a mktemp sandbox, stub docker on PATH, a throwaway HTTP
# server standing in for Strata. Needs Linux (strata.sh is Linux-only) and python3;
# skips elsewhere. The "bridge" is 127.0.0.2 (the whole 127/8 range is local on Linux).
set -uo pipefail

if [[ "$(uname -s)" != "Linux" ]] || ! command -v python3 >/dev/null 2>&1; then
    echo "skip - needs Linux and python3"
    exit 0
fi

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

TMP="$(mktemp -d)"
cleanup() {
    [[ -f "$TMP/state/strata-bridge.pid" ]] && kill "$(cat "$TMP/state/strata-bridge.pid")" 2>/dev/null
    [[ -n "${UPSTREAM_PID:-}" ]] && kill "$UPSTREAM_PID" 2>/dev/null
    rm -rf "$TMP"
}
trap cleanup EXIT

# Sandboxed copy of the scripts so REPO_DIR/docker/.env resolve inside $TMP.
mkdir -p "$TMP/repo/docker" "$TMP/state" "$TMP/bin" "$TMP/www"
cp -R "$REPO_DIR/scripts" "$TMP/repo/scripts"
STRATA="$TMP/repo/scripts/strata.sh"

KEY="test-key-0123456789abcdef"
printf '%s\n' "$KEY" > "$TMP/repo/docker/.llama-api-key"; chmod 600 "$TMP/repo/docker/.llama-api-key"
echo '{"loaded":true}' > "$TMP/www/health"

PORT="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1])')"

printf '#!/usr/bin/env bash\nif [[ "$1 $2" == "network inspect" ]]; then echo 127.0.0.2; fi\n' > "$TMP/bin/docker"
chmod +x "$TMP/bin"/*

FAKE="$TMP/strata"
mkdir -p "$FAKE"
: > "$FAKE/setup.sh"
printf '#!/bin/bash\nsleep 60\n' > "$FAKE/run-x.sh"
# Strata quotes every token of the command line, the flag included.
printf '#!/bin/bash\nexec echo "--engine" "strata" "--config" "%s/strata-x.json" "--port" "%s"\n' "$FAKE" "$PORT" >> "$FAKE/run-x.sh"
chmod +x "$FAKE/run-x.sh"
CFG="$FAKE/strata-x.json"
fresh_cfg() { echo '{"host":"0.0.0.0","api_key":"old-key","parallel":1}' > "$CFG"; chmod 644 "$CFG"; }

export PATH="$TMP/bin:$PATH"
export OPENMONO_STATE_DIR="$TMP/state"
export STRATA_DIR="$FAKE" INFERENCE_PORT="$PORT"
export STRATA_WAIT_STEPS=1 STRATA_WAIT_SECS=0
unset STRATA_HOST STRATA_BRIDGE_HOST STRATA_API_KEY LLAMA_API_KEY

mode() { stat -c '%a' "$1"; }
stop_all() { bash "$STRATA" stop >/dev/null 2>&1 || true; pkill -f "$FAKE/run-x.sh" 2>/dev/null || true; }

# ── 1. Default start: loopback config, key from the key file, 0600, relay up ─────────
fresh_cfg
bash "$STRATA" start >"$TMP/out1" 2>&1
[[ "$(python3 -c "import json;print(json.load(open('$CFG'))['host'])")" == "127.0.0.1" ]] \
    && ok "default bind is loopback (an old 0.0.0.0 config is repaired)" || bad "host not repaired to 127.0.0.1"
[[ "$(python3 -c "import json;print(json.load(open('$CFG'))['api_key'])")" == "$KEY" ]] \
    && ok "config carries the shared key from the key file" || bad "config key wrong"
[[ "$(mode "$CFG")" == "600" ]] && ok "run config is mode 0600" || bad "run config mode is $(mode "$CFG")"
ls "$FAKE"/.strata-cfg.* >/dev/null 2>&1 && bad "temp config file left behind" || ok "no temp config file left behind"
grep -qF "$KEY" "$TMP/out1" && bad "key printed in start output" || ok "key is not printed"

# ── 2. The relay on the bridge address reaches a loopback-only server ────────────────
(cd "$TMP/www" && exec python3 -m http.server "$PORT" --bind 127.0.0.1 >/dev/null 2>&1) &
UPSTREAM_PID=$!
for _ in $(seq 1 30); do curl -sf "http://127.0.0.1:$PORT/health" >/dev/null 2>&1 && break; sleep 0.1; done
if [[ "$(curl -sf --max-time 3 "http://127.0.0.2:$PORT/health" 2>/dev/null)" == '{"loaded":true}' ]]; then
    ok "bridge address relays to the loopback server"
else
    bad "relay on the bridge address did not answer"
fi
relay_pid="$(cat "$TMP/state/strata-bridge.pid" 2>/dev/null || true)"
if [[ -n "$relay_pid" ]] && ! tr '\0' ' ' < "/proc/$relay_pid/cmdline" | grep -qF "$KEY"; then
    ok "relay command line carries no key"
else
    bad "relay missing or key on its command line"
fi
ss -ltn 2>/dev/null | grep -q "0.0.0.0:$PORT\|\*:$PORT" && bad "something listens on all interfaces" || ok "nothing listens on all interfaces"

# ── 3. Stop takes the relay down ─────────────────────────────────────────────────────
kill "$UPSTREAM_PID" 2>/dev/null; UPSTREAM_PID=""; sleep 0.2
stop_all
sleep 0.3
if curl -sf --max-time 2 "http://127.0.0.2:$PORT/health" >/dev/null 2>&1 || [[ -f "$TMP/state/strata-bridge.pid" ]]; then
    bad "relay still up after stop"
else
    ok "stop removes the relay"
fi

# ── 4. Opt-outs and the keyless guard ────────────────────────────────────────────────
fresh_cfg
STRATA_BRIDGE_HOST=off bash "$STRATA" start >/dev/null 2>&1
[[ -f "$TMP/state/strata-bridge.pid" ]] && bad "STRATA_BRIDGE_HOST=off still started a relay" || ok "STRATA_BRIDGE_HOST=off starts no relay"
stop_all

mv "$TMP/repo/docker/.llama-api-key" "$TMP/key.bak"
fresh_cfg
if STRATA_HOST=0.0.0.0 bash "$STRATA" start >"$TMP/out2" 2>&1; then
    bad "non-loopback bind without a key was allowed"
else
    ok "non-loopback bind without a key is refused"
fi
mv "$TMP/key.bak" "$TMP/repo/docker/.llama-api-key"
fresh_cfg
STRATA_HOST=0.0.0.0 bash "$STRATA" start >/dev/null 2>&1
[[ "$(python3 -c "import json;print(json.load(open('$CFG'))['host'])")" == "0.0.0.0" ]] \
    && ok "explicit LAN bind with a key is honored" || bad "explicit STRATA_HOST not applied"
[[ -f "$TMP/state/strata-bridge.pid" ]] && bad "wildcard bind also started a relay" || ok "wildcard bind needs no relay"
stop_all

# ── 5. Static checks ─────────────────────────────────────────────────────────────────
grep -v '^[[:space:]]*#' "$REPO_DIR/scripts/strata.sh" | grep -q -- '--api-key' \
    && bad "strata.sh still passes --api-key on a command line" || ok "strata.sh never passes the key as an argument"
grep -q '0\.0\.0\.0' <(grep -v '^[[:space:]]*#' "$REPO_DIR/scripts/strata.sh" | grep 'STRATA_HOST:-') \
    && bad "STRATA_HOST still defaults to 0.0.0.0" || ok "STRATA_HOST no longer defaults to 0.0.0.0"

# The config helper tightens a group/world-readable file even when nothing else changes.
echo "{\"host\":\"127.0.0.1\",\"api_key\":\"$KEY\"}" > "$CFG"; chmod 644 "$CFG"
OM_STRATA_KEY="$KEY" python3 "$REPO_DIR/scripts/lib/strata-config.py" "$CFG" --host 127.0.0.1 >/dev/null
[[ "$(mode "$CFG")" == "600" ]] && ok "config helper tightens an existing 0644 file" || bad "config helper left mode $(mode "$CFG")"

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]] || exit 1
