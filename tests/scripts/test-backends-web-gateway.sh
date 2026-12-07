#!/usr/bin/env bash
# `openmono config backends` handles a per-backend web gateway URL and key like the
# C# CLI and the ACP API: URL in backends.json, key only in backend-secrets.json as
# "<name>@web_gateway", list output shows presence only. Runs in a throwaway HOME.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
eq()  { if [[ "$2" == "$3" ]]; then ok "$1"; else bad "$1 (got '$3', want '$2')"; fi; }
mode() { stat -c '%a' "$1" 2>/dev/null || stat -f '%Lp' "$1"; }
command -v jq >/dev/null || { echo "skip: jq not installed"; exit 0; }

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
om() { HOME="$T" OPENMONO_DATA_DIR="$T/.openmono" "$REPO_DIR/openmono" config backends "$@" 2>&1; }
B="$T/.openmono/backends.json"; S="$T/.openmono/backend-secrets.json"
mkdir -p "$T/.openmono"; echo '{"llm":{"endpoint":"http://127.0.0.1:1/v1"}}' > "$T/.openmono/settings.json"

out=$(om add relay --endpoint https://relay.example.invalid/v1 --key mk-1 \
        --web-gateway https://gw.example.invalid/ --web-gateway-key gk-1); rc=$?
eq "add exit 0" 0 "$rc"
[[ "$out" != *gk-1* && "$out" != *mk-1* ]] && ok "add output has no keys" || bad "add output has no keys"
eq "url in backends.json (trailing slash trimmed)" "https://gw.example.invalid" "$(jq -r '.relay.web_gateway' "$B")"
grep -q 'gk-1\|mk-1' "$B" && bad "backends.json has no keys" || ok "backends.json has no keys"
eq "gateway key in secrets" "gk-1" "$(jq -r '."relay@web_gateway"' "$S")"
eq "model key in secrets" "mk-1" "$(jq -r '.relay' "$S")"
eq "secrets 0600" "600" "$(mode "$S")"

out=$(om list)
[[ "$out" == *"web_gateway=https://gw.example.invalid"*"gateway key=set"* ]] && ok "list shows gateway + key presence" || bad "list shows gateway + key presence: $out"
[[ "$out" != *gk-1* && "$out" != *mk-1* ]] && ok "list has no keys" || bad "list has no keys"

out=$(om set relay --web-gateway http://gw2.example.invalid:8080 --web-gateway-key gk-2 --model m2); rc=$?
eq "set exit 0" 0 "$rc"
eq "set updates url" "http://gw2.example.invalid:8080" "$(jq -r '.relay.web_gateway' "$B")"
eq "set updates model" "m2" "$(jq -r '.relay.default_model' "$B")"
eq "set updates gateway key" "gk-2" "$(jq -r '."relay@web_gateway"' "$S")"
eq "set keeps model key" "mk-1" "$(jq -r '.relay' "$S")"

om set relay --web-gateway none >/dev/null; eq "none clears url" "false" "$(jq '.relay | has("web_gateway")' "$B")"
om set relay --web-gateway-key "" >/dev/null; eq "empty clears gateway key" "false" "$(jq 'has("relay@web_gateway")' "$S")"

om set relay --web-gateway ftp://bad >/dev/null; [[ $? -ne 0 ]] && ok "set rejects non-http url" || bad "set rejects non-http url"
om add x --endpoint https://e.invalid --web-gateway nope >/dev/null; [[ $? -ne 0 ]] && ok "add rejects bad url" || bad "add rejects bad url"
om add 'y@web_gateway' --endpoint https://e.invalid >/dev/null; [[ $? -ne 0 ]] && ok "add rejects reserved name" || bad "add rejects reserved name"
om set missing --model m >/dev/null; [[ $? -ne 0 ]] && ok "set refuses unknown backend" || bad "set refuses unknown backend"

om set relay --web-gateway-key gk-3 >/dev/null
om remove relay >/dev/null
eq "remove drops model key" "false" "$(jq 'has("relay")' "$S")"
eq "remove drops gateway key" "false" "$(jq 'has("relay@web_gateway")' "$S")"

echo "passed=$pass failed=$fail"
[[ $fail -eq 0 ]]
