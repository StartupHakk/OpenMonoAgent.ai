#!/usr/bin/env bash
# The retired shared ACP token (~/.openmono/acp.token) is hidden from the agent
# container by docker/openmono-wrapper.sh with a /dev/null:ro mount, only when the
# file exists, and the user's file is never deleted or changed. Self-contained.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
TARGET="/home/agent/.openmono/acp.token"

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
mkdir -p "$T/bin" "$T/home" "$T/ws"
printf '#!/usr/bin/env bash\nprintf "%%s\\n" "$@"\n' > "$T/bin/docker"; chmod +x "$T/bin/docker"
run() { (cd "$T/ws" && HOME="$T/home" PATH="$T/bin:$PATH" OPENMONO_NO_GIT_AUTH=1 bash "$REPO_DIR/docker/openmono-wrapper.sh" --version 2>&1); }

# No legacy file: no overlay, and the wrapper does not create one.
out="$(run)"
grep -q -- "$TARGET" <<<"$out" && bad "no overlay without the file" || ok "no overlay without the file"
[[ -e "$T/home/.openmono/acp.token" ]] && bad "wrapper must not create acp.token" || ok "wrapper does not create acp.token"

# Legacy file present: overlaid read-only after the ~/.openmono mount; file untouched.
( umask 077; printf 'legacy-token-fixture\n' > "$T/home/.openmono/acp.token" )
before="$(cksum < "$T/home/.openmono/acp.token")"
out="$(run)"
grep -qx -- "/dev/null:${TARGET}:ro" <<<"$out" && ok "overlay /dev/null:ro when the file exists" || bad "overlay /dev/null:ro when the file exists"
data_line=$(grep -n -x -- "$T/home/.openmono:/home/agent/.openmono" <<<"$out" | cut -d: -f1)
shadow_line=$(grep -n -x -- "/dev/null:${TARGET}:ro" <<<"$out" | cut -d: -f1)
[[ -n "$data_line" && -n "$shadow_line" && "$shadow_line" -gt "$data_line" ]] && ok "overlay follows the ~/.openmono mount" || bad "overlay follows the ~/.openmono mount"
[[ "$(cksum < "$T/home/.openmono/acp.token")" == "$before" ]] && ok "user's acp.token left unchanged" || bad "user's acp.token left unchanged"
grep -q 'legacy-token-fixture' <<<"$out" && bad "token value never on the docker command line" || ok "token value never on the docker command line"

echo "passed=$pass failed=$fail"
[[ $fail -eq 0 ]]
