#!/usr/bin/env bash
# openmono agent --acp-only and docker/openmono-wrapper.sh publish the ACP port
# on loopback and mount ~/.local/state/openmono/acp/port-<port> (0700) at
# /run/openmono/acp. The token file is not created here and never appears in argv.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
# shellcheck source=../../scripts/lib/acp-token.sh
source "$REPO_DIR/scripts/lib/acp-token.sh"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
eq()  { if [[ "$2" == "$3" ]]; then ok "$1"; else bad "$1 (got '$3', want '$2')"; fi; }

eq "no flag prints nothing" "" "$(om_acp_only_port --version)"
eq "bare --acp-only is the default port" "7475" "$(om_acp_only_port --acp-only)"
eq "--acp-only true is on" "7475" "$(om_acp_only_port --acp-only true)"
eq "--acp-only false is off" "" "$(om_acp_only_port --acp-only false)"
eq "--acp-port selects the port" "7600" "$(om_acp_only_port --acp-only --acp-port 7600)"
eq "--acp-port= form" "7601" "$(om_acp_only_port --acp-port=7601 --acp-only)"
if om_acp_only_port --acp-only --acp-port nope >/dev/null 2>&1; then
    bad "--acp-port nope is rejected"
else
    ok "--acp-port nope is rejected"
fi

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
export HOME="$T/home" XDG_STATE_HOME="$T/state"
mkdir -p "$HOME"
args="$(om_acp_docker_args 7475)"
dir="$T/state/openmono/acp/port-7475"
eq "prepare prints the port publish" "127.0.0.1:7475:7475" "$(printf '%s\n' "$args" | sed -n '2p')"
printf '%s\n' "$args" | grep -qx -- "${dir}:/run/openmono/acp" \
    && ok "mounts the host token dir at /run/openmono/acp" \
    || bad "mounts the host token dir at /run/openmono/acp"
printf '%s\n' "$args" | grep -qx -- "OPENMONO_ACP_TOKEN_DIR=/run/openmono/acp" \
    && ok "sets the token directory, not the token" \
    || bad "sets the token directory, not the token"
printf '%s\n' "$args" | grep -qx -- "HOST_ACP_PORT=7475" \
    && ok "publishes HOST_ACP_PORT" || bad "publishes HOST_ACP_PORT"
[[ -d "$dir" ]] && ok "token directory exists" || bad "token directory exists"
m="$(stat -c '%a' "$dir" 2>/dev/null || stat -f '%Lp' "$dir")"
eq "token directory is 0700" "700" "$m"
[[ -e "$dir/acp.token" ]] && bad "launcher does not create acp.token" || ok "launcher does not create acp.token"
# A pre-existing token is removed so the agent writes a fresh one; mode stays 0700.
( umask 077; printf 'stale\n' > "$dir/acp.token" )
om_acp_prepare_token_dir 7475 >/dev/null
[[ -e "$dir/acp.token" ]] && bad "stale token removed" || ok "stale token removed"
eq "directory stays 0700" "700" "$(stat -c '%a' "$dir" 2>/dev/null || stat -f '%Lp' "$dir")"

# The wrapper actually passes those arguments to docker.
mkdir -p "$T/bin" "$T/ws"
printf '#!/usr/bin/env bash\nprintf "%%s\\n" "$@"\n' > "$T/bin/docker"
chmod +x "$T/bin/docker"
run() {
    (cd "$T/ws" && HOME="$HOME" XDG_STATE_HOME="$XDG_STATE_HOME" PATH="$T/bin:$PATH" \
        OPENMONO_NO_GIT_AUTH=1 bash "$REPO_DIR/docker/openmono-wrapper.sh" "$@")
}
out="$(run --acp-only --acp-port 7600)"
printf '%s\n' "$out" | grep -qx -- "127.0.0.1:7600:7600" \
    && ok "wrapper publishes the requested port on loopback" \
    || bad "wrapper publishes the requested port on loopback"
printf '%s\n' "$out" | grep -q -- ":/run/openmono/acp$" \
    && ok "wrapper mounts the token directory" || bad "wrapper mounts the token directory"
printf '%s\n' "$out" | grep -qx -- "stale" && bad "wrapper never puts a token on the command line" \
    || ok "wrapper never puts a token on the command line"
pdir="$XDG_STATE_HOME/openmono/acp/port-7600"
eq "wrapper directory is 0700" "700" "$(stat -c '%a' "$pdir" 2>/dev/null || stat -f '%Lp' "$pdir")"
out_off="$(run --acp-only false)"
printf '%s\n' "$out_off" | grep -q -- "/run/openmono/acp" \
    && bad "--acp-only false does not mount a token dir" \
    || ok "--acp-only false does not mount a token dir"

grep -q 'om_acp_docker_args' "$REPO_DIR/openmono" \
    && ok "openmono agent path uses the token mount helper" \
    || bad "openmono agent path uses the token mount helper"
grep -q 'om_acp_only_port' "$REPO_DIR/openmono" \
    && ok "openmono agent path detects --acp-only" \
    || bad "openmono agent path detects --acp-only"

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]]
