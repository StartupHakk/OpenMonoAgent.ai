#!/usr/bin/env bash
# ──────────────────────────────────────────────────────────────────────────────
# OpenMono.ai — the inference server key file.
#
# The shared inference key (LLAMA_API_KEY in docker/.env) reaches the Docker
# llama-server and the Caddy gateway as a file, never as a container environment
# variable (anything in `environment:` is readable with `docker inspect`). The
# compose file mounts this file as the `llama_api_key` secret; llama-server reads
# it with --api-key-file (LLAMA_ARG_API_KEY_FILE) and Caddy with a {file.*}
# placeholder. The native macOS llama-server and Strata read the same file.
#
# The file sits beside docker/.env (0600), never in ~/.openmono, which agent
# containers mount. docker/.env stays the place installers and the launcher
# record the key; every writer calls om_llama_key_file_write (or _sync) so the
# file never drifts from it.
#
#   om_llama_key_file_path <docker-dir>        path (OPENMONO_INFERENCE_KEY_FILE wins)
#   om_llama_key_file_write <file> <key>       atomic 0600 write; refuses an empty key
#   om_llama_key_file_sync <docker-dir>        mirror docker/.env LLAMA_API_KEY into the file
#   om_llama_key_file_ok <file>                true when the file holds a key
#
# Sourceable, no side effects, no dependencies beyond coreutils.
# ──────────────────────────────────────────────────────────────────────────────

om_llama_key_file_path() {
    local docker_dir="${1:-.}"
    printf '%s' "${OPENMONO_INFERENCE_KEY_FILE:-$docker_dir/.llama-api-key}"
}

# A key line: anything but blanks and #-comments (llama-server's file format).
om_llama_key_file_ok() {
    local file="$1"
    [[ -f "$file" && -r "$file" ]] || return 1
    grep -Eq '^[[:space:]]*[^#[:space:]]' "$file"
}

om_llama_key_file_write() {
    local file="$1" key="${2:-}" dir tmp cur=""
    key="${key%$'\r'}"
    key="${key//$'\n'/}"
    [[ -n "$key" ]] || return 1
    # Unchanged: keep the inode, so a running container's bind mount stays valid.
    if [[ -f "$file" ]]; then
        IFS= read -r cur < "$file" 2>/dev/null || true
        if [[ "$cur" == "$key" ]]; then
            chmod 0600 "$file" 2>/dev/null || true
            return 0
        fi
    fi
    dir="$(dirname "$file")"
    mkdir -p "$dir" || return 1
    tmp="$(umask 077; mktemp "$dir/.llama-api-key.XXXXXX")" || return 1
    if ( umask 077; printf '%s\n' "$key" > "$tmp" ) && chmod 0600 "$tmp" && mv -f "$tmp" "$file"; then
        chmod 0600 "$file" 2>/dev/null || true
        return 0
    fi
    rm -f "$tmp"
    return 1
}

om_llama_key_file_sync() {
    local docker_dir="${1:-.}" env_file key="" line
    env_file="$docker_dir/.env"
    if [[ -f "$env_file" ]]; then
        line="$(grep '^LLAMA_API_KEY=' "$env_file" 2>/dev/null | head -n 1 || true)"
        key="${line#*=}"
        key="${key//[[:space:]]/}"
    fi
    [[ -n "$key" ]] || return 0
    om_llama_key_file_write "$(om_llama_key_file_path "$docker_dir")" "$key"
}
