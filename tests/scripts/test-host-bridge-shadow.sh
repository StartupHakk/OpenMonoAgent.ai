#!/usr/bin/env bash
# Every agent-container launch path hides ~/.openmono/host-bridge.json (the host
# daemon's pair secret and host-exec policy) from the sandbox with a /dev/null
# mount, so an agent cannot pair itself or loosen the policy. Self-contained.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
SHADOW_TARGET="/home/agent/.openmono/host-bridge.json"

# 1. compose: the agent service carries the shadow (host-bridge's AgentContainer
#    runs `docker compose run ... agent`, so it inherits it).
svc="$(awk '/^  agent:/{f=1;next} f&&/^  [a-z][a-z0-9_-]*:$/{f=0} f' "$REPO_DIR/docker/docker-compose.yml")"
grep -qE "^\s*- /dev/null:${SHADOW_TARGET}(:ro)?\s*$" <<<"$svc" && ok "compose agent service shadows host-bridge.json" \
    || bad "compose agent service shadows host-bridge.json"
grep -q 'compose -f .* run .*{ContainerName}' "$REPO_DIR/src/OpenMono.HostBridge/AgentContainer.cs" \
    && grep -q 'agent --acp-only' "$REPO_DIR/src/OpenMono.HostBridge/AgentContainer.cs" \
    && ok "host-bridge AgentContainer launches via compose run of the agent service" \
    || bad "host-bridge AgentContainer launches via compose run of the agent service"

# 2. docker/openmono-wrapper.sh: run it with a fake docker that prints its argv.
T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
mkdir -p "$T/bin" "$T/home" "$T/ws"
printf '#!/usr/bin/env bash\nprintf "%%s\\n" "$@"\n' > "$T/bin/docker"; chmod +x "$T/bin/docker"
out="$(cd "$T/ws" && HOME="$T/home" PATH="$T/bin:$PATH" OPENMONO_NO_GIT_AUTH=1 bash "$REPO_DIR/docker/openmono-wrapper.sh" --version 2>&1)"
grep -qx -- "/dev/null:${SHADOW_TARGET}:ro" <<<"$out" && ok "wrapper passes the /dev/null shadow" || bad "wrapper passes the /dev/null shadow"
data_line=$(grep -n -x -- "$T/home/.openmono:/home/agent/.openmono" <<<"$out" | cut -d: -f1)
shadow_line=$(grep -n -x -- "/dev/null:${SHADOW_TARGET}:ro" <<<"$out" | cut -d: -f1)
[[ -n "$data_line" && -n "$shadow_line" && "$shadow_line" -gt "$data_line" ]] && ok "shadow follows the ~/.openmono mount" || bad "shadow follows the ~/.openmono mount"
f="$T/home/.openmono/host-bridge.json"
[[ "$(cat "$f" 2>/dev/null)" == "{}" ]] && ok "wrapper seeds a missing host-bridge.json as {}" || bad "wrapper seeds a missing host-bridge.json as {}"
m=$(stat -c '%a' "$f" 2>/dev/null || stat -f '%Lp' "$f"); [[ "$m" == "600" ]] && ok "seeded file is 0600" || bad "seeded file is 0600 (got $m)"
echo '{"pair_secret":"keep"}' > "$f"
(cd "$T/ws" && HOME="$T/home" PATH="$T/bin:$PATH" OPENMONO_NO_GIT_AUTH=1 bash "$REPO_DIR/docker/openmono-wrapper.sh" --version >/dev/null 2>&1)
grep -q '"keep"' "$f" && ok "wrapper never overwrites an existing host-bridge.json" || bad "wrapper never overwrites an existing host-bridge.json"
grep -qE 'PAIR_SECRET|HOST_INVITE' <<<"$out" && bad "no pairing credential passed" || ok "no pairing credential passed"

echo "passed=$pass failed=$fail"
[[ $fail -eq 0 ]]
