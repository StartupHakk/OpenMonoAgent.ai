#!/usr/bin/env bash
# om_bearer_curl (scripts/lib/curl-key.sh) must hand the bearer key to curl on stdin
# (`curl -K -`), never as an argument: argv is visible to every user via ps and
# /proc/<pid>/cmdline. Self-contained: a recording curl stub on PATH, no network.
set -uo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
mkdir -p "$TMP/bin"
cat > "$TMP/bin/curl" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$@" > "$CURL_ARGV"
if [[ " $* " == *" -K - "* ]]; then cat > "$CURL_STDIN"; else : > "$CURL_STDIN"; fi
STUB
chmod +x "$TMP/bin/curl"
export PATH="$TMP/bin:$PATH" CURL_ARGV="$TMP/argv" CURL_STDIN="$TMP/stdin"

# shellcheck source=../../scripts/lib/curl-key.sh
source "$REPO_DIR/scripts/lib/curl-key.sh"

KEY='k3y-Abc123_secret'
om_bearer_curl "$KEY" -sf --max-time 3 "http://127.0.0.1:7474/health"
if grep -qF "$KEY" "$CURL_ARGV"; then bad "key appears in curl argv"; else ok "key is not in curl argv"; fi
if [[ "$(cat "$CURL_STDIN")" == "header = \"Authorization: Bearer $KEY\"" ]]; then
    ok "key is delivered as a curl config on stdin"
else
    bad "unexpected stdin config"
fi
grep -qx -- '-K' "$CURL_ARGV" && ok "curl is called with -K -" || bad "curl was not called with -K"
grep -qx 'http://127.0.0.1:7474/health' "$CURL_ARGV" && ok "caller arguments are passed through" || bad "caller arguments lost"

# Quotes and backslashes are escaped for the config syntax.
om_bearer_curl 'a"b\c' http://x
if [[ "$(cat "$CURL_STDIN")" == 'header = "Authorization: Bearer a\"b\\c"' ]]; then
    ok "quotes and backslashes in a key are escaped"
else
    bad "escaping wrong: $(cat "$CURL_STDIN")"
fi

# No key: plain curl, no header, no -K.
om_bearer_curl "" -sf http://x
if grep -qx -- '-K' "$CURL_ARGV" || [[ -s "$CURL_STDIN" ]]; then bad "empty key still sent a header"; else ok "empty key sends no header"; fi

# Static guard: no script passes a key variable to curl with -H.
hits="$(grep -rnE 'curl .*-H "Authorization: Bearer \$\{?(key|hk|PERF_API_KEY|LLAMA_API_KEY|_strata_key)' \
    "$REPO_DIR/openmono" "$REPO_DIR/scripts" 2>/dev/null | grep -v '^.*: *#' || true)"
if [[ -z "$hits" ]]; then ok "no curl -H Authorization with an inference key remains in openmono/scripts"; else bad "key on curl argv:"; echo "$hits"; fi

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]] || exit 1
