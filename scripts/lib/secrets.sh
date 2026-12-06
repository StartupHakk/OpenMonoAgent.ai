#!/usr/bin/env bash
# backend-secrets.json helpers (jq). Keys for inference backends and web gateways live
# in ~/.openmono/backend-secrets.json (0600), never in settings.json or backends.json:
#   "default"        default backend key (formerly settings.json llm.api_key)
#   "<name>"         a named backend's model key
#   "<name>@web_gateway" / "@web_gateway"   per-backend / global web gateway key
# Values are never printed by these helpers except by om_secret_get (callers must not echo it).

# om_secrets_file_for <settings.json path>  -> sibling backend-secrets.json
om_secrets_file_for() {
    printf '%s/backend-secrets.json' "$(dirname "${1:-$HOME/.openmono/settings.json}")"
}

# om_secret_get <secrets file> <name>
om_secret_get() {
    local file="$1" name="$2"
    [[ -f "$file" ]] || return 0
    jq -r --arg n "$name" 'if type == "object" then (.[$n] // empty) else empty end' "$file" 2>/dev/null || true
}

# om_secret_set <secrets file> <name> <value>   (empty value removes the entry)
# Atomic, 0600 from creation. Refuses to replace a file that is not valid JSON.
om_secret_set() {
    local file="$1" name="$2" value="${3:-}" tmp dir
    dir="$(dirname "$file")"
    mkdir -p "$dir" || return 1
    if [[ -f "$file" ]] && ! jq -e 'type == "object"' "$file" >/dev/null 2>&1; then
        echo "error: $file is not valid JSON; not changed" >&2
        return 1
    fi
    tmp="$(umask 077; mktemp "$dir/.backend-secrets.json.tmp.XXXXXX")" || return 1
    # The value reaches jq through its environment, not argv: the process list
    # (ps, /proc/<pid>/cmdline) is readable by every user, the environment is not.
    if ( umask 077
         if [[ -f "$file" ]]; then cat "$file"; else echo '{}'; fi \
           | OM_SECRET_VALUE="$value" jq --arg n "$name" \
               '(env.OM_SECRET_VALUE // "") as $v | if $v == "" then del(.[$n]) else .[$n] = $v end'
       ) > "$tmp"; then
        chmod 0600 "$tmp" && mv "$tmp" "$file" && chmod 0600 "$file"
    else
        rm -f "$tmp"
        return 1
    fi
}

# om_secret_read <path|->
# Print a key read from a file, or from stdin with "-" (hidden prompt on a
# terminal). Only the first line is used; a trailing CR and surrounding
# whitespace are dropped. An empty key is an error (clear a key explicitly with
# an empty argument instead). Warns when the file is readable by other users.
# Lets `openmono config` take keys without putting them on the command line,
# where they would land in shell history and the process list.
om_secret_read() {
    local src="${1:-}" line="" m
    if [[ -z "$src" ]]; then
        echo "error: missing key file path" >&2
        return 1
    fi
    if [[ "$src" == "-" ]]; then
        if [[ -t 0 ]]; then
            printf 'Key (input hidden): ' >&2
            IFS= read -rs line || true
            echo "" >&2
        else
            IFS= read -r line || true
        fi
    else
        if [[ ! -f "$src" || ! -r "$src" ]]; then
            echo "error: key file not found or not readable: $src" >&2
            return 1
        fi
        m="$(stat -c '%a' "$src" 2>/dev/null || stat -f '%Lp' "$src" 2>/dev/null || echo 600)"
        if [[ "${m: -2}" != "00" ]]; then
            echo "warning: $src is readable by other users (mode $m) — chmod 600 it" >&2
        fi
        IFS= read -r line < "$src" || true
    fi
    line="${line%$'\r'}"
    line="${line#"${line%%[![:space:]]*}"}"
    line="${line%"${line##*[![:space:]]}"}"
    if [[ -z "$line" ]]; then
        echo "error: no key read from $([[ "$src" == "-" ]] && echo stdin || echo "$src")" >&2
        return 1
    fi
    printf '%s' "$line"
}

# om_default_key_get <settings.json>
# The default backend key: settings.json llm.api_key (not yet migrated) else secrets "default".
om_default_key_get() {
    local settings="$1" key=""
    [[ -f "$settings" ]] && key="$(jq -r '.llm.api_key // empty' "$settings" 2>/dev/null || true)"
    [[ -n "$key" ]] || key="$(om_secret_get "$(om_secrets_file_for "$settings")" default)"
    printf '%s' "$key"
}

# _om_settings_del_api_key <settings.json>  (atomic, 0600)
_om_settings_del_api_key() {
    local settings="$1" tmp
    [[ -f "$settings" ]] || return 0
    jq -e '.llm | type == "object" and has("api_key")' "$settings" >/dev/null 2>&1 || return 0
    tmp="$(umask 077; mktemp "${settings}.tmp.XXXXXX")" || return 1
    if ( umask 077; jq 'del(.llm.api_key)' "$settings" > "$tmp" ); then
        chmod 0600 "$tmp" && mv "$tmp" "$settings" && chmod 0600 "$settings"
    else
        rm -f "$tmp"
        return 1
    fi
}

# om_default_key_set <settings.json> <key>
# Stores the default backend key in backend-secrets.json and removes any plaintext
# llm.api_key from settings.json (only after the secrets write succeeded).
om_default_key_set() {
    local settings="$1" key="$2"
    om_secret_set "$(om_secrets_file_for "$settings")" default "$key" || return 1
    _om_settings_del_api_key "$settings"
}

# om_migrate_default_key <settings.json>
# Idempotent migration of llm.api_key into backend-secrets.json. Backs settings.json up
# first (timestamped, 0600). A different "default" key already in the secrets file is a
# conflict: nothing changes and the function returns 2.
om_migrate_default_key() {
    local settings="$1" key existing secrets backup
    [[ -f "$settings" ]] || return 0
    jq -e '.llm | type == "object" and has("api_key")' "$settings" >/dev/null 2>&1 || return 0
    key="$(jq -r '.llm.api_key // empty' "$settings" 2>/dev/null || true)"
    secrets="$(om_secrets_file_for "$settings")"
    existing="$(om_secret_get "$secrets" default)"
    if [[ -n "$key" && -n "$existing" && "$key" != "$existing" ]]; then
        echo "warning: llm.api_key in $settings differs from the 'default' key in $secrets; neither was changed" >&2
        return 2
    fi
    backup="${settings}.bak-$(date -u +%Y%m%d-%H%M%S)-pre-key-migration"
    [[ -e "$backup" ]] || ( umask 077; cp -p "$settings" "$backup" && chmod 0600 "$backup" ) || return 1
    if [[ -n "$key" && -z "$existing" ]]; then
        om_secret_set "$secrets" default "$key" || return 1
    fi
    _om_settings_del_api_key "$settings"
}
