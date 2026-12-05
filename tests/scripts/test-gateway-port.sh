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

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]] || exit 1