#!/usr/bin/env bash
# `openmono config` takes keys without putting them on the command line:
# --key-file PATH / --key-stdin for `backends add|set|set-key` (and the
# --web-gateway-key-* twins) and for `config set llm.api_key|web.gateway_key`.
# The key must not reach any child process's argv (jq/curl are shimmed to log
# their arguments). Runs in a throwaway HOME.
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
eq()  { if [[ "$2" == "$3" ]]; then ok "$1"; else bad "$1 (got '$3', want '$2')"; fi; }
command -v jq >/dev/null || { echo "skip: jq not installed"; exit 0; }

T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
# argv shims: record every jq/curl command line, then run the real tool.
mkdir -p "$T/shim"; ARGV_LOG="$T/argv.log"; : > "$ARGV_LOG"
for tool in jq curl; do
    real="$(command -v "$tool")" || continue
    printf '#!/usr/bin/env bash\nprintf "%%s\\n" "%s $*" >> "%s"\nexec "%s" "$@"\n' "$tool" "$ARGV_LOG" "$real" > "$T/shim/$tool"
    chmod +x "$T/shim/$tool"
done
om()  { HOME="$T" OPENMONO_DATA_DIR="$T/.openmono" PATH="$T/shim:$PATH" "$REPO_DIR/openmono" config "$@"; }
B="$T/.openmono/backends.json"; S="$T/.openmono/backend-secrets.json"
mkdir -p "$T/.openmono"; echo '{"llm":{"endpoint":"http://127.0.0.1:1/v1"}}' > "$T/.openmono/settings.json"
kf() { ( umask 077; printf "$2" > "$T/$1" ); echo "$T/$1"; }

# backends add: model key from stdin, gateway key from a file
gwf="$(kf gw.key 'gk-file-1\n')"
out=$(printf 'mk-stdin-1\n' | om backends add relay --endpoint http://127.0.0.1:1 --key-stdin --web-gateway https://gw.example.invalid --web-gateway-key-file "$gwf" 2>&1); rc=$?
eq "add --key-stdin --web-gateway-key-file exit 0" 0 "$rc"
eq "model key from stdin" "mk-stdin-1" "$(jq -r '.relay' "$S")"
eq "gateway key from file (newline trimmed)" "gk-file-1" "$(jq -r '."relay@web_gateway"' "$S")"
[[ "$out" != *mk-stdin-1* && "$out" != *gk-file-1* ]] && ok "add output has no keys" || bad "add output leaks a key"
[[ "$out" != *"tip:"* ]] && ok "no inline-key tip for file/stdin input" || bad "tip shown for file/stdin input"

# both keys from stdin in one command is refused
printf 'a\n' | om backends add r2 --endpoint http://127.0.0.1:1 --key-stdin --web-gateway-key-stdin >/dev/null 2>"$T/err"; rc=$?
[[ $rc -ne 0 ]] && grep -q "only one key can be read from stdin" "$T/err" && ok "two stdin keys refused" || bad "two stdin keys accepted (rc=$rc)"

# set: --key-file (CRLF + spaces trimmed) and --web-gateway-key-stdin
mf="$(kf m2.key '  mk-file-2 \r\n')"
out=$(printf 'gk-stdin-2' | om backends set relay --key-file "$mf" --web-gateway-key-stdin 2>&1); rc=$?
eq "set --key-file --web-gateway-key-stdin exit 0" 0 "$rc"
eq "set model key from file (CRLF/space trimmed)" "mk-file-2" "$(jq -r '.relay' "$S")"
eq "set gateway key from stdin (no newline)" "gk-stdin-2" "$(jq -r '."relay@web_gateway"' "$S")"

# set-key
sf="$(kf s3.key 'mk-file-3\nsecond-line-ignored\n')"
om backends set-key relay --key-file "$sf" >/dev/null 2>&1; eq "set-key --key-file (first line)" "mk-file-3" "$(jq -r '.relay' "$S")"
printf 'mk-stdin-4\n' | om backends set-key relay --key-stdin >/dev/null 2>&1; eq "set-key --key-stdin" "mk-stdin-4" "$(jq -r '.relay' "$S")"
om backends set-key relay --key-file "$T/nope.key" >/dev/null 2>"$T/err"; rc=$?
[[ $rc -ne 0 ]] && grep -q "not found or not readable" "$T/err" && ok "missing key file is an error" || bad "missing key file accepted"
eq "failed read leaves the key unchanged" "mk-stdin-4" "$(jq -r '.relay' "$S")"
ef="$(kf empty.key '\n')"
om backends set-key relay --key-file "$ef" >/dev/null 2>&1; [[ $? -ne 0 ]] && ok "empty key file is an error" || bad "empty key file accepted"
om backends set-key relay --key-stdin </dev/null >/dev/null 2>&1; [[ $? -ne 0 ]] && ok "empty stdin is an error" || bad "empty stdin accepted"
eq "key still unchanged" "mk-stdin-4" "$(jq -r '.relay' "$S")"
wf="$T/world.key"; printf 'mk-world-5\n' > "$wf"; chmod 0644 "$wf"
om backends set-key relay --key-file "$wf" >/dev/null 2>"$T/err"
grep -q "readable by other users" "$T/err" && ok "warns on a group/world-readable key file" || bad "no warning for a 0644 key file"
eq "...but still stores it" "mk-world-5" "$(jq -r '.relay' "$S")"
om backends set-key relay "" >/dev/null 2>&1; eq "set-key with an empty argument still clears" "false" "$(jq 'has("relay")' "$S")"

# config set llm.api_key / web.gateway_key
lf="$(kf llm.key 'llm-file-6\n')"
out=$(om set llm.api_key --key-file "$lf" 2>&1); rc=$?
eq "config set llm.api_key --key-file exit 0" 0 "$rc"
eq "default key from file" "llm-file-6" "$(jq -r '.default' "$S")"
[[ "$out" != *llm-file-6* ]] && ok "config set output has no key" || bad "config set output leaks the key"
printf 'llm-stdin-7\n' | om set llm.api_key --key-stdin >/dev/null 2>&1; eq "config set llm.api_key --key-stdin" "llm-stdin-7" "$(jq -r '.default' "$S")"
printf 'gw-stdin-8\n' | om set web.gateway_key --key-stdin >/dev/null 2>&1; eq "config set web.gateway_key --key-stdin" "gw-stdin-8" "$(jq -r '."@web_gateway"' "$S")"
gf="$(kf g9.key 'gw-file-9')"
om set web.gateway_key --key-file "$gf" >/dev/null 2>&1; eq "config set web.gateway_key --key-file" "gw-file-9" "$(jq -r '."@web_gateway"' "$S")"
grep -q 'llm-\|gw-' "$T/.openmono/settings.json" && bad "a key landed in settings.json" || ok "settings.json has no keys"
om set inference.port --key-file "$gf" >/dev/null 2>&1; [[ $? -ne 0 ]] && ok "--key-file refused for non-secret settings" || bad "--key-file accepted for inference.port"

# inline keys still work, with a tip on stderr
om backends set-key relay inline-10 >/dev/null 2>"$T/err"
eq "inline set-key still works" "inline-10" "$(jq -r '.relay' "$S")"
grep -q -- "--key-file" "$T/err" && ok "inline key prints the --key-file/--key-stdin tip" || bad "no tip for inline key"
om set llm.api_key inline-11 >/dev/null 2>"$T/err"
grep -q -- "--key-stdin" "$T/err" && ok "inline llm.api_key prints the tip" || bad "no tip for inline llm.api_key"

# no key from file/stdin ever reached a child process's argv
leak=""
for k in mk-stdin-1 gk-file-1 mk-file-2 gk-stdin-2 mk-file-3 mk-stdin-4 mk-world-5 llm-file-6 llm-stdin-7 gw-stdin-8 gw-file-9 inline-10 inline-11; do
    grep -q -- "$k" "$ARGV_LOG" && leak="$leak $k"
done
[[ -s "$ARGV_LOG" ]] && ok "jq/curl shims recorded $(wc -l < "$ARGV_LOG" | tr -d ' ') calls" || bad "shims recorded nothing"
[[ -z "$leak" ]] && ok "no key on any jq/curl command line" || bad "keys on argv:$leak"
grep -q '^curl .*-K -' "$ARGV_LOG" && ok "model probe sends the key via curl config on stdin" || bad "probe did not use -K -"

# help mentions the flags
# captured first: `grep -q` closing a pipe early trips pipefail (SIGPIPE)
help_out="$(om backends 2>&1)"
grep -q -- "--key-file" <<<"$help_out" && ok "backends help documents --key-file" || bad "backends help lacks --key-file"
help_out="$(om --help 2>&1)"
grep -q -- "--key-stdin" <<<"$help_out" && ok "config help documents --key-stdin" || bad "config help lacks --key-stdin"

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]] || exit 1
