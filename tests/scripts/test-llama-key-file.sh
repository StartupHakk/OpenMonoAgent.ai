#!/usr/bin/env bash
# Tests for scripts/lib/llama-key.sh — the 0600 inference key file the Docker
# llama-server and the Caddy gateway read as a compose secret — plus static
# checks that every script that writes LLAMA_API_KEY to docker/.env also writes
# the file, so the two never drift.
# Self-contained: mktemp dirs only; no docker, no network, no real state.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }
check_eq() { if [[ "$2" == "$3" ]]; then ok "$1"; else bad "$1 (want '$2', got '$3')"; fi; }

# shellcheck source=../../scripts/lib/llama-key.sh
source "$REPO_DIR/scripts/lib/llama-key.sh" || { echo "FAIL - cannot source llama-key.sh"; exit 1; }

T="$(mktemp -d)"
trap 'rm -rf "$T"' EXIT
mode_of() { stat -c '%a' "$1" 2>/dev/null || stat -f '%Lp' "$1"; }
inode_of() { stat -c '%i' "$1" 2>/dev/null || stat -f '%i' "$1"; }

unset OPENMONO_INFERENCE_KEY_FILE
check_eq "path: beside docker/.env by default" "$T/docker/.llama-api-key" "$(om_llama_key_file_path "$T/docker")"
check_eq "path: OPENMONO_INFERENCE_KEY_FILE wins" "/elsewhere/k" "$(OPENMONO_INFERENCE_KEY_FILE=/elsewhere/k om_llama_key_file_path "$T/docker")"

F="$T/docker/.llama-api-key"
om_llama_key_file_write "$F" "" && bad "write: refuses an empty key" || ok "write: refuses an empty key"
[[ -e "$F" ]] && bad "write: no file for an empty key" || ok "write: no file for an empty key"

om_llama_key_file_write "$F" "first-key" && ok "write: succeeds" || bad "write: succeeds"
check_eq "write: mode 0600" "600" "$(mode_of "$F")"
check_eq "write: one line with the key" "first-key" "$(cat "$F")"
om_llama_key_file_ok "$F" && ok "ok: a written key is accepted" || bad "ok: a written key is accepted"

ino="$(inode_of "$F")"
om_llama_key_file_write "$F" "first-key"
check_eq "write: unchanged key keeps the inode (running bind mounts stay valid)" "$ino" "$(inode_of "$F")"
om_llama_key_file_write "$F" "second-key"
check_eq "write: a new key replaces the content" "second-key" "$(cat "$F")"
check_eq "write: still 0600 after replace" "600" "$(mode_of "$F")"
ls "$T/docker"/.llama-api-key.* >/dev/null 2>&1 && bad "write: no temp files left" || ok "write: no temp files left"

printf '\n' > "$T/blank"; printf '# only a comment\n  \n' > "$T/comment"; : > "$T/empty"
for f in blank comment empty missing; do
    om_llama_key_file_ok "$T/$f" && bad "ok: $f file is refused" || ok "ok: $f file is refused"
done

# sync: docker/.env -> key file
mkdir -p "$T/s/docker"
printf 'INFERENCE_PORT=7474\n' > "$T/s/docker/.env"
om_llama_key_file_sync "$T/s/docker"
[[ -e "$T/s/docker/.llama-api-key" ]] && bad "sync: no key in .env writes nothing" || ok "sync: no key in .env writes nothing"
printf 'LLAMA_API_KEY=env-key\n' >> "$T/s/docker/.env"
om_llama_key_file_sync "$T/s/docker" && ok "sync: succeeds" || bad "sync: succeeds"
check_eq "sync: file mirrors docker/.env" "env-key" "$(cat "$T/s/docker/.llama-api-key")"
check_eq "sync: file is 0600" "600" "$(mode_of "$T/s/docker/.llama-api-key")"
out="$(om_llama_key_file_sync "$T/s/docker" 2>&1)"
check_eq "sync: prints nothing (never the key)" "" "$out"

# ── Static: every LLAMA_API_KEY writer also writes the key file ──────────────
# A writer is a line that appends LLAMA_API_KEY=<value> to an env file or calls
# _env_set LLAMA_API_KEY. Each such script must also write the key file.
writers=(openmono scripts/apply_settings.sh scripts/install_macos.sh scripts/rtx3060-12gb.sh
         scripts/setup-tunnel-inference.sh scripts/macos/inference.sh)
for f in "${writers[@]}"; do
    if grep -qE "echo \"LLAMA_API_KEY=|printf 'LLAMA_API_KEY=|echo \"LLAMA_API_KEY=\\\$|_env_set LLAMA_API_KEY" "$REPO_DIR/$f"; then
        grep -qE 'om_llama_key_file_write|native_inference_key_file' "$REPO_DIR/$f" \
            && ok "$f: writes the key file wherever it writes LLAMA_API_KEY" \
            || bad "$f: writes LLAMA_API_KEY without the key file"
    else
        bad "$f: expected to write LLAMA_API_KEY (update this list)"
    fi
done
# No other script writes the key.
others="$(grep -rlE "echo \"LLAMA_API_KEY=|printf 'LLAMA_API_KEY=|_env_set LLAMA_API_KEY" "$REPO_DIR/openmono" "$REPO_DIR/scripts" 2>/dev/null \
    | sed "s|^$REPO_DIR/||" | sort)"
want="$(printf '%s\n' "${writers[@]}" | sort)"
check_eq "no unlisted script writes LLAMA_API_KEY" "$want" "$others"

grep -qE '^_llama_key_prepare\(\)' "$REPO_DIR/openmono" && ok "launcher: _llama_key_prepare defined" || bad "launcher: _llama_key_prepare defined"
awk '/^_compose\(\) \{/,/^\}/' "$REPO_DIR/openmono" | grep -q '_llama_key_prepare' \
    && ok "launcher: every _compose call prepares the key file" || bad "launcher: every _compose call prepares the key file"
# Direct `docker compose up ... llama-server` calls prepare it too.
n_up="$(grep -cE 'docker compose up -d( --force-recreate)? llama-server$|docker compose up -d --force-recreate llama-server >' "$REPO_DIR/openmono" || true)"
n_prep="$(grep -B3 -E 'docker compose up -d( --force-recreate)? llama-server( |$)' "$REPO_DIR/openmono" | grep -c '_llama_key_prepare' || true)"
(( n_prep >= 3 )) && ok "launcher: direct llama-server starts prepare the key file ($n_prep of $n_up)" \
    || bad "launcher: direct llama-server starts prepare the key file ($n_prep of $n_up)"

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]]
