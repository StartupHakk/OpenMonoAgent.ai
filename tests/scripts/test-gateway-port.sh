#!/usr/bin/env bash
# Tests for scripts/lib/ports.sh — gateway port default + web.gateway migration.
# Self-contained: uses only mktemp dirs and fake files; touches no real state.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"

pass=0
fail=0
ok()   { echo "ok   - $*"; pass=$((pass + 1)); }
bad()  { echo "FAIL - $*"; fail=$((fail + 1)); }

# check_eq <desc> <want> <got>
check_eq() {
    if [[ "$2" == "$3" ]]; then ok "$1"; else bad "$1 (want '$2', got '$3')"; fi
}

if ! source "$REPO_DIR/scripts/lib/ports.sh"; then
    echo "FAIL - cannot source scripts/lib/ports.sh"
    exit 1
fi

T="$(mktemp -d)"
trap 'rm -rf "$T"' EXIT

# (i) env without GATEWAY_PORT -> default
printf 'INFERENCE_PORT=7474\n' > "$T/env_no_gw"
check_eq "env without GATEWAY_PORT prints the shared default" \
    "$OM_GATEWAY_PORT_DEFAULT" "$(om_gateway_port "$T/env_no_gw")"

# (ii) env with GATEWAY_PORT=9999 -> 9999
printf 'GATEWAY_PORT=9999\n' > "$T/env_9999"
check_eq "env with GATEWAY_PORT=9999 prints 9999" "9999" "$(om_gateway_port "$T/env_9999")"

# missing env file -> default (not empty)
check_eq "missing env file prints the shared default" \
    "$OM_GATEWAY_PORT_DEFAULT" "$(om_gateway_port "$T/does_not_exist")"

# ── gateway bind address ────────────────────────────────────────────────────
check_eq "gateway bind defaults to loopback" "127.0.0.1" "$OM_GATEWAY_BIND_DEFAULT"
check_eq "env without GATEWAY_BIND prints the loopback default" \
    "127.0.0.1" "$(om_gateway_bind "$T/env_no_gw")"
check_eq "missing env file prints the loopback default" \
    "127.0.0.1" "$(om_gateway_bind "$T/does_not_exist")"
printf 'GATEWAY_BIND=0.0.0.0\n' > "$T/env_bind_all"
check_eq "GATEWAY_BIND=0.0.0.0 is honored" "0.0.0.0" "$(om_gateway_bind "$T/env_bind_all")"
printf 'GATEWAY_BIND="192.0.2.10"\n' > "$T/env_bind_q"
check_eq "a quoted GATEWAY_BIND is unquoted" "192.0.2.10" "$(om_gateway_bind "$T/env_bind_q")"
printf 'GATEWAY_BIND=\n' > "$T/env_bind_empty"
check_eq "an empty GATEWAY_BIND falls back to loopback" "127.0.0.1" "$(om_gateway_bind "$T/env_bind_empty")"

check_eq "Linux publishes on the docker bridge gateway IP too" \
    "172.17.0.1" "$(om_gateway_bridge_bind Linux 172.17.0.1)"
check_eq "Docker Desktop (Darwin) needs no bridge publish" \
    "127.0.0.1" "$(om_gateway_bridge_bind Darwin 192.168.65.1)"
check_eq "Linux without a bridge IP falls back to loopback" \
    "127.0.0.1" "$(om_gateway_bridge_bind Linux '')"
check_eq "a malformed bridge IP is ignored" \
    "127.0.0.1" "$(om_gateway_bridge_bind Linux 'not-an-ip;rm')"

# docker-compose.yml must keep the same literals as ports.sh and publish only on
# the bind variables (never a bare "<port>:8080", which binds every interface).
COMPOSE="$REPO_DIR/docker/docker-compose.yml"
if grep -qF '"${GATEWAY_BIND:-'"$OM_GATEWAY_BIND_DEFAULT"'}:${GATEWAY_PORT:-'"$OM_GATEWAY_PORT_DEFAULT"'}:8080"' "$COMPOSE"; then
    ok "compose publishes the gateway on \${GATEWAY_BIND} with the shared defaults"
else
    bad "compose gateway publish does not match ports.sh defaults"
fi
if grep -qF '"${GATEWAY_BRIDGE_BIND:-'"$OM_GATEWAY_BIND_DEFAULT"'}:${GATEWAY_PORT:-'"$OM_GATEWAY_PORT_DEFAULT"'}:8080"' "$COMPOSE"; then
    ok "compose adds the bridge publish address with a loopback default"
else
    bad "compose bridge publish address missing or mismatched"
fi
if grep -nE '^\s*-\s*"\$\{GATEWAY_PORT[^"]*:8080"' "$COMPOSE" >/dev/null; then
    bad "compose publishes the gateway without a bind address (all interfaces)"
else
    ok "compose never publishes the gateway on all interfaces by default"
fi

# The Docker llama-server publishes on loopback by default, like the gateway.
check_eq "inference bind defaults to loopback" "127.0.0.1" "$OM_INFERENCE_BIND_DEFAULT"
check_eq "env without INFERENCE_BIND prints the loopback default" "127.0.0.1" "$(om_inference_bind "$T/env_no_gw")"
printf 'INFERENCE_BIND=0.0.0.0\n' > "$T/env_inf_all"
check_eq "INFERENCE_BIND=0.0.0.0 is honored" "0.0.0.0" "$(om_inference_bind "$T/env_inf_all")"
printf 'INFERENCE_BIND=\n' > "$T/env_inf_empty"
check_eq "an empty INFERENCE_BIND falls back to loopback" "127.0.0.1" "$(om_inference_bind "$T/env_inf_empty")"
if grep -qF '"${INFERENCE_BIND:-'"$OM_INFERENCE_BIND_DEFAULT"'}:${INFERENCE_PORT:-7474}:7474"' "$COMPOSE"; then
    ok "compose publishes llama-server on \${INFERENCE_BIND} with the loopback default"
else
    bad "compose llama-server publish does not match ports.sh defaults"
fi
if grep -qF '"${INFERENCE_BRIDGE_BIND:-'"$OM_INFERENCE_BIND_DEFAULT"'}:${INFERENCE_PORT:-7474}:7474"' "$COMPOSE"; then
    ok "compose adds the llama-server bridge publish address with a loopback default"
else
    bad "compose llama-server bridge publish missing or mismatched"
fi
if grep -nE '^\s*-\s*"\$\{INFERENCE_PORT[^"]*:7474"' "$COMPOSE" >/dev/null; then
    bad "compose publishes llama-server without a bind address (all interfaces)"
else
    ok "compose never publishes llama-server on all interfaces by default"
fi
if grep -q 'export INFERENCE_BRIDGE_BIND=' "$REPO_DIR/openmono"; then
    ok "launcher exports the llama-server bridge publish address"
else
    bad "launcher does not export INFERENCE_BRIDGE_BIND"
fi

# om_host_probe_url follows a non-loopback bind, and defaults to 127.0.0.1.
check_eq "probe URL uses OM_GATEWAY_PROBE_HOST when the gateway binds one interface" \
    "http://192.0.2.10:47480" "$(OM_GATEWAY_PROBE_HOST=192.0.2.10 om_host_probe_url 'http://host.docker.internal:47480')"

if ! command -v jq >/dev/null 2>&1; then
    echo "SKIP - jq not installed; skipping migration cases"
    echo "pass=$pass fail=$fail"
    exit 0
fi

# (iii) legacy local URL -> migrated to :47480, settings file rewritten
LEGACY_URL="http://host.docker.internal:${OM_GATEWAY_PORT_LEGACY}"
printf '{"web":{"gateway":"%s"}}' "$LEGACY_URL" > "$T/s_legacy"
got="$(om_migrate_web_gateway "$T/s_legacy" "$OM_GATEWAY_PORT_DEFAULT")"
check_eq "legacy host.docker.internal URL migrates" \
    "migrated:${LEGACY_URL} -> http://host.docker.internal:${OM_GATEWAY_PORT_DEFAULT}" "$got"
check_eq "migrated settings.json holds the new URL" \
    "http://host.docker.internal:${OM_GATEWAY_PORT_DEFAULT}" "$(jq -r '.web.gateway' "$T/s_legacy")"

# (iv) other port on a local host -> untouched
printf '{"web":{"gateway":"http://host.docker.internal:9999"}}' > "$T/s_custom"
got="$(om_migrate_web_gateway "$T/s_custom" "$OM_GATEWAY_PORT_DEFAULT")"
check_eq "custom local port is unchanged" "unchanged:other-port" "$got"
check_eq "unchanged settings.json keeps its port" \
    "http://host.docker.internal:9999" "$(jq -r '.web.gateway' "$T/s_custom")"

# (v) remote host on the legacy port -> untouched
REMOTE_LEGACY_URL="https://gw.example.com:${OM_GATEWAY_PORT_LEGACY}"
printf '{"web":{"gateway":"%s"}}' "$REMOTE_LEGACY_URL" > "$T/s_remote"
got="$(om_migrate_web_gateway "$T/s_remote" "$OM_GATEWAY_PORT_DEFAULT")"
check_eq "remote host is unchanged" "unchanged:remote-host" "$got"
check_eq "remote settings.json untouched" \
    "$REMOTE_LEGACY_URL" "$(jq -r '.web.gateway' "$T/s_remote")"

# (vi) missing web key -> untouched
printf '{}' > "$T/s_empty"
got="$(om_migrate_web_gateway "$T/s_empty" "$OM_GATEWAY_PORT_DEFAULT")"
check_eq "missing web key is unchanged" "unchanged:no-key" "$got"
check_eq "settings.json without web key stays valid JSON" \
    "0" "$(jq -e '.web == null or .web.gateway == null' "$T/s_empty" >/dev/null 2>&1; echo $?)"

# effective port equal to the legacy port -> nothing to migrate
printf '{"web":{"gateway":"http://localhost:%s"}}' "$OM_GATEWAY_PORT_LEGACY" > "$T/s_eff_legacy"
got="$(om_migrate_web_gateway "$T/s_eff_legacy" "$OM_GATEWAY_PORT_LEGACY")"
check_eq "effective port == legacy port is unchanged" "unchanged:already-effective" "$got"

# --check mode reports but does not write
CHECK_LEGACY_URL="http://127.0.0.1:${OM_GATEWAY_PORT_LEGACY}"
printf '{"web":{"gateway":"%s"}}' "$CHECK_LEGACY_URL" > "$T/s_check"
got="$(om_migrate_web_gateway "$T/s_check" "$OM_GATEWAY_PORT_DEFAULT" --check)"
check_eq "--check reports the pending migration" \
    "migrated:${CHECK_LEGACY_URL} -> http://127.0.0.1:${OM_GATEWAY_PORT_DEFAULT}" "$got"
check_eq "--check leaves the legacy URL exactly as-is" \
    "$CHECK_LEGACY_URL" "$(jq -r '.web.gateway' "$T/s_check")"

# om_host_probe_url: host.docker.internal is a container-only name, so host-side
# probes rewrite it to 127.0.0.1 (scheme/port/path kept); other hosts unchanged.
check_eq "probe URL rewrites host.docker.internal to 127.0.0.1" \
    "http://127.0.0.1:47480" "$(om_host_probe_url 'http://host.docker.internal:47480')"
check_eq "probe URL keeps localhost unchanged" \
    "http://localhost:47480" "$(om_host_probe_url 'http://localhost:47480')"
check_eq "probe URL keeps a remote host unchanged" \
    "https://gw.example.com:47480" "$(om_host_probe_url 'https://gw.example.com:47480')"
check_eq "probe URL preserves a path after the rewrite" \
    "http://127.0.0.1:47480/base" "$(om_host_probe_url 'http://host.docker.internal:47480/base')"

# Legacy GATEWAY_PORT=7480 moves to the current default when that port is free.
# An explicit OPENMONO_GATEWAY_PORT and a busy target stay put.
unset OPENMONO_GATEWAY_PORT || true
export OM_MOCK_BUSY_PORTS=
printf 'INFERENCE_PORT=7474\nGATEWAY_PORT=%s\n' "$OM_GATEWAY_PORT_LEGACY" > "$T/env_legacy"
got="$(om_migrate_gateway_port_env "$T/env_legacy" --check)"
check_eq "--check reports a legacy GATEWAY_PORT migration" \
    "migrated:${OM_GATEWAY_PORT_LEGACY} -> ${OM_GATEWAY_PORT_DEFAULT}" "$got"
check_eq "--check leaves GATEWAY_PORT=legacy" \
    "$OM_GATEWAY_PORT_LEGACY" "$(om_env_gateway_port_raw "$T/env_legacy")"
got="$(om_migrate_gateway_port_env "$T/env_legacy")"
check_eq "legacy GATEWAY_PORT migrates when the new default is free" \
    "migrated:${OM_GATEWAY_PORT_LEGACY} -> ${OM_GATEWAY_PORT_DEFAULT}" "$got"
check_eq "env file holds the new default" \
    "$OM_GATEWAY_PORT_DEFAULT" "$(om_env_gateway_port_raw "$T/env_legacy")"
check_eq "other env keys survive the port migration" \
    "7474" "$(sed -n 's/^INFERENCE_PORT=//p' "$T/env_legacy")"

printf 'GATEWAY_PORT=9999\n' > "$T/env_custom_keep"
got="$(om_migrate_gateway_port_env "$T/env_custom_keep")"
check_eq "a custom GATEWAY_PORT is not migrated" "unchanged:not-legacy" "$got"
check_eq "custom GATEWAY_PORT stays 9999" "9999" "$(om_env_gateway_port_raw "$T/env_custom_keep")"

printf 'GATEWAY_PORT=%s\n' "$OM_GATEWAY_PORT_LEGACY" > "$T/env_busy"
OM_MOCK_BUSY_PORTS="$OM_GATEWAY_PORT_DEFAULT"
got="$(om_migrate_gateway_port_env "$T/env_busy")"
check_eq "a busy new default leaves the legacy port" "unchanged:target-busy" "$got"
check_eq "busy target does not rewrite the env file" \
    "$OM_GATEWAY_PORT_LEGACY" "$(om_env_gateway_port_raw "$T/env_busy")"
unset OM_MOCK_BUSY_PORTS

printf 'GATEWAY_PORT=%s\n' "$OM_GATEWAY_PORT_LEGACY" > "$T/env_pin"
OPENMONO_GATEWAY_PORT="$OM_GATEWAY_PORT_LEGACY"
got="$(om_migrate_gateway_port_env "$T/env_pin")"
check_eq "OPENMONO_GATEWAY_PORT pins the legacy port" "unchanged:explicit" "$got"
unset OPENMONO_GATEWAY_PORT
export OM_MOCK_BUSY_PORTS=

printf '{"local":{"endpoint":"http://127.0.0.1:7474","web_gateway":"http://127.0.0.1:%s"},"relay":{"endpoint":"https://relay.example","web_gateway":"https://gw.example.com:%s"}}\n' \
    "$OM_GATEWAY_PORT_LEGACY" "$OM_GATEWAY_PORT_LEGACY" > "$T/backends.json"
got="$(om_migrate_backends_gateway "$T/backends.json" "$OM_GATEWAY_PORT_DEFAULT")"
check_eq "one local backend web_gateway migrates" "migrated:1" "$got"
check_eq "local web_gateway uses the new port" \
    "http://127.0.0.1:${OM_GATEWAY_PORT_DEFAULT}" "$(jq -r '.local.web_gateway' "$T/backends.json")"
check_eq "remote web_gateway is unchanged" \
    "https://gw.example.com:${OM_GATEWAY_PORT_LEGACY}" "$(jq -r '.relay.web_gateway' "$T/backends.json")"
check_eq "backend endpoint is unchanged" \
    "http://127.0.0.1:7474" "$(jq -r '.local.endpoint' "$T/backends.json")"

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]] || exit 1