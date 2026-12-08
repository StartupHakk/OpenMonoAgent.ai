#!/usr/bin/env bash
# scripts/lib/secrets.sh: the default backend key (llm.api_key) and web gateway keys
# live in backend-secrets.json (0600), never in settings.json. Self-contained (temp dirs).
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
# shellcheck source=../../scripts/lib/secrets.sh
source "$REPO_DIR/scripts/lib/secrets.sh"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
eq()  { if [[ "$2" == "$3" ]]; then ok "$1"; else bad "$1 (got '$3', want '$2')"; fi; }
mode() { stat -c '%a' "$1" 2>/dev/null || stat -f '%Lp' "$1"; }

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT

# 1. migration moves the key, backs up, 0600, idempotent
mkdir -p "$T/a"; S="$T/a/settings.json"
echo '{"llm":{"endpoint":"http://x:1","api_key":"k-one"},"web":{"gateway":"http://g:2"}}' > "$S"
om_migrate_default_key "$S"; rc=$?
eq "migration exit 0" 0 "$rc"
eq "key moved to secrets" "k-one" "$(om_secret_get "$T/a/backend-secrets.json" default)"
eq "settings no longer has llm.api_key" "false" "$(jq '.llm | has("api_key")' "$S")"
eq "other settings kept" "http://g:2" "$(jq -r '.web.gateway' "$S")"
eq "secrets file 0600" "600" "$(mode "$T/a/backend-secrets.json")"
eq "settings file 0600" "600" "$(mode "$S")"
b=$(ls "$T/a"/settings.json.bak-*-pre-key-migration 2>/dev/null | head -1)
[[ -n "$b" ]] && ok "backup written" || bad "backup written"
[[ -n "$b" ]] && eq "backup 0600" "600" "$(mode "$b")"
[[ -n "$b" ]] && eq "backup does not keep the key" "null" "$(jq -r '.llm.api_key // "null"' "$b")"
[[ -n "$b" ]] && eq "backup keeps the other settings" "http://g:2" "$(jq -r '.web.gateway' "$b")"
om_migrate_default_key "$S"; eq "second run exit 0 (idempotent)" 0 "$?"
eq "still one backup" "1" "$(ls "$T/a"/settings.json.bak-* | wc -l | tr -d ' ')"
eq "get reads from secrets" "k-one" "$(om_default_key_get "$S")"

# 1b. a leftover backup is scrubbed on the next run; a key that was never stored is kept
mkdir -p "$T/a/backups/layout-old"
printf '%s\n' '{"llm":{"api_key":"k-one","model":"m"}}' > "$T/a/settings.json.bak-20200101-000000-pre-key-migration"
printf '%s\n' '{"llm":{"api_key":"not-stored"}}' > "$T/a/backups/layout-old/settings.json"
# the successful migration above already removed the key from settings
om_scrub_key_migration_backups "$S"
eq "stale backup scrubbed" "null" "$(jq -r '.llm.api_key // "null"' "$T/a/settings.json.bak-20200101-000000-pre-key-migration")"
eq "stale backup keeps other fields" "m" "$(jq -r '.llm.model' "$T/a/settings.json.bak-20200101-000000-pre-key-migration")"
eq "unstored layout copy is kept" "not-stored" "$(jq -r '.llm.api_key' "$T/a/backups/layout-old/settings.json")"

# 2. conflict: different key already in secrets -> nothing changes, rc 2
mkdir -p "$T/b"; S="$T/b/settings.json"
echo '{"llm":{"api_key":"k-settings"}}' > "$S"
echo '{"default":"k-secrets","other":"o"}' > "$T/b/backend-secrets.json"; chmod 600 "$T/b/backend-secrets.json"
om_migrate_default_key "$S" 2>/dev/null; eq "conflict returns 2" 2 "$?"
eq "conflict keeps settings key" "k-settings" "$(jq -r '.llm.api_key' "$S")"
eq "conflict keeps secrets key" "k-secrets" "$(om_secret_get "$T/b/backend-secrets.json" default)"

# 3. same key in both -> settings copy removed
mkdir -p "$T/c"; S="$T/c/settings.json"
echo '{"llm":{"api_key":"same"}}' > "$S"; echo '{"default":"same"}' > "$T/c/backend-secrets.json"
om_migrate_default_key "$S"; eq "same-key exit 0" 0 "$?"
eq "same-key settings stripped" "false" "$(jq '.llm | has("api_key")' "$S")"

# 4. set keeps other entries; empty value removes; refuses invalid JSON
mkdir -p "$T/d"; S="$T/d/settings.json"; echo '{"llm":{"api_key":"old"}}' > "$S"
echo '{"relay":"r-key"}' > "$T/d/backend-secrets.json"
om_default_key_set "$S" "new-key"
eq "set writes default" "new-key" "$(om_secret_get "$T/d/backend-secrets.json" default)"
eq "set keeps other entries" "r-key" "$(om_secret_get "$T/d/backend-secrets.json" relay)"
eq "set strips settings copy" "false" "$(jq '.llm | has("api_key")' "$S")"
om_secret_set "$T/d/backend-secrets.json" "@web_gateway" "gw"
eq "gateway key stored" "gw" "$(om_secret_get "$T/d/backend-secrets.json" "@web_gateway")"
om_secret_set "$T/d/backend-secrets.json" "@web_gateway" ""
eq "empty value removes" "" "$(om_secret_get "$T/d/backend-secrets.json" "@web_gateway")"
echo 'not json' > "$T/d/bad.json"
om_secret_set "$T/d/bad.json" x y 2>/dev/null; eq "invalid JSON refused" 1 "$?"
eq "invalid JSON untouched" "not json" "$(cat "$T/d/bad.json")"

# 5. no plaintext writer of llm.api_key into settings.json is left in the scripts
if grep -nE "\.llm\.api_key[[:space:]]*=[[:space:]]*\\\$k|\[\"api_key\"\][[:space:]]*=[[:space:]]*api_key" \
        "$REPO_DIR/openmono" "$REPO_DIR/scripts/apply_settings.sh" "$REPO_DIR/scripts/macos/inference.sh" \
        "$REPO_DIR/scripts/install_macos.sh" "$REPO_DIR/scripts/rtx3060-12gb.sh" >/dev/null; then
    bad "a script still writes llm.api_key into settings.json"
else
    ok "no script writes llm.api_key into settings.json"
fi

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]] || exit 1
