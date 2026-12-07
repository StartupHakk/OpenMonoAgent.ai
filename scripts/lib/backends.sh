#!/usr/bin/env bash
# Default-backend helpers (jq), the shell twin of the agent's DefaultBackendStore.
#
# backends.json + backend-secrets.json are the one place the default model's connection
# lives: endpoint, model, context-size cap and key. Everything here takes the data directory
# (normally ~/.openmono) and edits the *default backend* — the entry flagged "default": true,
# else the legacy "_default_backend" pointer, else the only entry. When there is none, one is
# created and flagged: "local" for a loopback endpoint, else "relay-<port>" (never a backend
# literally named "default"). Rules and file formats match the C# side; a conformance test
# (tests/scripts/test-backend-config-conformance.sh) runs both against the same cases.
#
# om_bk_mirror keeps a copy of the endpoint and model in settings.json and of the key under the
# legacy "default" secret, so agent images that predate this layout keep working. Nothing here
# reads the mirror back as the source of truth. Keys never appear in argv (they reach jq through
# the environment) or in output. Requires jq; secrets.sh is loaded first (om_secret_*).

[[ -n "${_OM_BACKENDS_SH:-}" ]] && return 0
_OM_BACKENDS_SH=1

_OM_BK_DEFAULT_ENDPOINT="http://localhost:7474"

om_bk_file() { printf '%s/backends.json' "$1"; }

# 0 when the endpoint's host is this machine (same rule as LoopbackAlias.IsLoopbackEndpoint).
om_bk_is_loopback() {
    local ep host
    ep="$(printf '%s' "${1:-}" | tr '[:upper:]' '[:lower:]')"
    [[ "$ep" == *://* ]] || return 1
    host="${ep#*://}"; host="${host%%[/?#]*}"; host="${host##*@}"
    case "$host" in
        \[::1\]*|::1) return 0 ;;
        \[*) return 1 ;;
    esac
    host="${host%%:*}"
    case "$host" in
        localhost|host.docker.internal) return 0 ;;
    esac
    [[ "$host" =~ ^127(\.[0-9]{1,3}){3}$ ]]
}

# 0 for an absolute http(s) URL with a host.
om_bk_valid_endpoint() {
    case "$1" in
        http://?*|https://?*) [[ "$1" != *[[:space:]]* ]] ;;
        *) return 1 ;;
    esac
}

# Prints the default backend's name (nothing when no entry is the default).
om_bk_default_name() {
    local f; f="$(om_bk_file "$1")"
    [[ -f "$f" ]] || return 0
    jq -r '
        [to_entries[] | select((.value | type) == "object")] as $e
        | ( ($e | map(select(.value.default == true)) | .[0].key)
            // (._default_backend as $p
                | if ($p | type) == "string" and $p != ""
                  then ($e | map(select((.key | ascii_downcase) == ($p | ascii_downcase))) | .[0].key)
                  else null end)
            // (if ($e | length) == 1 then $e[0].key else null end)
            // empty )' "$f" 2>/dev/null || true
}

# Prints one field of a backend entry ("" when absent).
om_bk_field() {
    local f; f="$(om_bk_file "$1")"
    [[ -f "$f" ]] || return 0
    jq -r --arg n "$2" --arg k "$3" '.[$n][$k] // empty | if type == "string" or type == "number" then tostring else empty end' "$f" 2>/dev/null || true
}

# local | relay-<port> | relay, made unique among the entries of <backends file>.
om_bk_name_for() {
    local ep="$1" f="$2" base="relay" rest hostport port scheme n=2 name
    if om_bk_is_loopback "$ep"; then
        base="local"
    else
        scheme="$(printf '%s' "${ep%%://*}" | tr '[:upper:]' '[:lower:]')"
        rest="${ep#*://}"; hostport="${rest%%[/?#]*}"; hostport="${hostport##*@}"
        port=""
        case "$hostport" in
            \[*\]:*) port="${hostport##*]:}" ;;
            \[*) ;;
            *:*) port="${hostport##*:}" ;;
        esac
        if [[ "$port" =~ ^[0-9]+$ ]] && ! { [[ "$scheme" == http && "$port" == 80 ]] || [[ "$scheme" == https && "$port" == 443 ]]; }; then
            base="relay-$port"
        fi
    fi
    name="$base"
    while [[ -f "$f" ]] && jq -e --arg n "$name" 'has($n)' "$f" >/dev/null 2>&1; do
        name="$base-$n"; n=$((n + 1))
    done
    printf '%s' "$name"
}

# The endpoint a settings.json still holds (pre-migration installs), or nothing.
om_bk_legacy_endpoint() {
    local s="$1/settings.json"
    [[ -f "$s" ]] || return 0
    jq -r '(.llm // {}) | objects | .endpoint // empty | strings' "$s" 2>/dev/null || true
}

# Atomic 0600 write of jq's output for <file> through the filter given in "$@".
_om_bk_jq_write() {
    local file="$1"; shift
    local tmp; tmp="$(umask 077; mktemp "$(dirname "$file")/.$(basename "$file").tmp.XXXXXX")" || return 1
    if ( umask 077; jq "$@" "$file" > "$tmp" ); then
        chmod 0600 "$tmp" && mv "$tmp" "$file" && chmod 0600 "$file"
    else
        rm -f "$tmp"; return 1
    fi
}

# Filter fragment: make $n the only default (flag + legacy pointer).
_OM_BK_FLAG='(with_entries(if (.value | type) == "object" and (.value | has("default")) and .key != $n then .value.default = false else . end))
             | .[$n].default = true | ._default_backend = $n'

# om_bk_apply <dir> <endpoint-for-new|""> <entry filter> [jq args...]
# Runs the filter on the default backend's entry (creating and flagging one when there is none).
# Prints the backend's name. The filter sees the entry as ".".
om_bk_apply() {
    local dir="$1" ep_new="$2" filter="$3"; shift 3
    local f name created=""
    f="$(om_bk_file "$dir")"
    mkdir -p "$dir" || return 1
    if [[ -f "$f" ]] && ! jq -e 'type == "object"' "$f" >/dev/null 2>&1; then
        echo "error: $f is not a valid JSON object — refusing to modify it" >&2
        return 1
    fi
    [[ -f "$f" ]] || ( umask 077; echo '{}' > "$f" )
    name="$(om_bk_default_name "$dir")"
    if [[ -z "$name" ]]; then
        [[ -n "$ep_new" ]] || ep_new="$(om_bk_legacy_endpoint "$dir")"
        [[ -n "$ep_new" ]] || ep_new="$_OM_BK_DEFAULT_ENDPOINT"
        name="$(om_bk_name_for "$ep_new" "$f")"
        local loc=false; om_bk_is_loopback "$ep_new" && loc=true
        _om_bk_jq_write "$f" --arg n "$name" --arg ep "$ep_new" --argjson loc "$loc" \
            '.[$n] = {name: $n, endpoint: $ep, provider_type: "openai-compat", is_local: $loc}' || return 1
    fi
    _om_bk_jq_write "$f" --arg n "$name" "$@" \
        "$_OM_BK_FLAG | .[\$n] |= (($filter) | del(.api_key))" || return 1
    printf '%s' "$name"
}

om_bk_set_endpoint() { # <dir> <endpoint>
    local dir="$1" ep="$2" name old wasloc=false loc=false
    name="$(om_bk_default_name "$dir")"
    [[ -n "$name" ]] && old="$(om_bk_field "$dir" "$name" endpoint)" || old=""
    om_bk_is_loopback "$old" && wasloc=true
    om_bk_is_loopback "$ep" && loc=true
    om_bk_apply "$dir" "$ep" '.endpoint = $ep | .is_local = $loc | (if ($loc | not) and $wasloc then del(.managed) else . end)' \
        --arg ep "$ep" --argjson loc "$loc" --argjson wasloc "$wasloc"
}

om_bk_set_model() { # <dir> <model|"" clears>
    om_bk_apply "$1" "" 'if $m == "" then del(.default_model) else .default_model = $m end' --arg m "$2"
}

om_bk_set_context() { # <dir> <tokens; 0 clears>
    om_bk_apply "$1" "" 'if $c > 0 then .context_size = $c else del(.context_size) end' --argjson c "$2"
}

# Stores the default backend's key (empty clears), secrets first; then removes a plaintext
# llm.api_key from settings.json. Prints the backend name.
om_bk_set_key() { # <dir> <key>
    local dir="$1" key="$2" name f
    f="$(om_bk_file "$dir")"
    name="$(om_bk_default_name "$dir")"
    if [[ -z "$name" ]]; then
        local ep; ep="$(om_bk_legacy_endpoint "$dir")"; [[ -n "$ep" ]] || ep="$_OM_BK_DEFAULT_ENDPOINT"
        name="$(om_bk_name_for "$ep" "$f")"
    fi
    om_secret_set "$dir/backend-secrets.json" "$name" "$key" || return 1
    om_bk_apply "$dir" "" '.' >/dev/null || return 1
    _om_settings_del_api_key "$dir/settings.json"
    printf '%s' "$name"
}

# Pre-migration installs: record the endpoint settings.json holds as the default backend, so a
# backend added next never silently replaces it.
om_bk_ensure_default_from_legacy() { # <dir>
    local dir="$1" name legacy_key new
    [[ -n "$(om_bk_default_name "$dir")" ]] && return 0
    [[ -n "$(om_bk_legacy_endpoint "$dir")" ]] || return 0
    legacy_key="$(om_secret_get "$dir/backend-secrets.json" default)"
    new="$(om_bk_apply "$dir" "" '.')" || return 1
    if [[ -n "$legacy_key" && -z "$(om_secret_get "$dir/backend-secrets.json" "$new")" ]]; then
        om_secret_set "$dir/backend-secrets.json" "$new" "$legacy_key" || return 1
    fi
}

# Copy of the default backend's endpoint/model in settings.json and of its key under the legacy
# "default" secret (only while no entry is really named "default"). Writes on a difference only.
om_bk_mirror() { # <dir>
    local dir="$1" name f ep model key s cur_ep cur_model
    f="$(om_bk_file "$dir")"; s="$dir/settings.json"
    name="$(om_bk_default_name "$dir")"
    [[ -n "$name" ]] || return 0
    ep="$(om_bk_field "$dir" "$name" endpoint)"
    [[ -n "$ep" ]] || return 0
    model="$(om_bk_field "$dir" "$name" default_model)"
    key="$(om_secret_get "$dir/backend-secrets.json" "$name")"

    if [[ -f "$s" ]] && ! jq -e 'type == "object"' "$s" >/dev/null 2>&1; then return 0; fi
    [[ -f "$s" ]] || ( umask 077; echo '{}' > "$s" )
    cur_ep="$(jq -r '(.llm // {}) | objects | .endpoint // empty | strings' "$s" 2>/dev/null || true)"
    cur_model="$(jq -r '(.llm // {}) | objects | .model // empty | strings' "$s" 2>/dev/null || true)"
    if [[ "$cur_ep" != "$ep" || ( -n "$model" && "$cur_model" != "$model" ) ]]; then
        _om_bk_jq_write "$s" --arg ep "$ep" --arg m "$model" \
            '.llm = ((.llm // {}) | if type == "object" then . else {} end) | .llm.endpoint = $ep | (if $m != "" then .llm.model = $m else . end)' || return 0
    fi

    if [[ "$(printf '%s' "$name" | tr '[:upper:]' '[:lower:]')" != default ]] \
       && ! jq -e 'to_entries | any((.key | ascii_downcase) == "default" and (.value | type) == "object")' "$f" >/dev/null 2>&1; then
        if [[ "$(om_secret_get "$dir/backend-secrets.json" default)" != "$key" ]]; then
            om_secret_set "$dir/backend-secrets.json" default "$key" || true
        fi
    fi
    return 0
}

# om_bk_ensure_managed <dir> <name> <endpoint> <model> <context|""> <key|""> <auto|yes|no>
# Records the inference server this machine runs (managed: "local"). Idempotent; a key is only
# written when given, so re-running an installer never rotates it. "auto" makes it the default
# only when there is no default or the current default is a managed local server.
om_bk_ensure_managed() {
    local dir="$1" pref="$2" ep="$3" model="$4" ctx="$5" key="$6" mk="${7:-auto}"
    local name="$pref" f current take=false
    f="$(om_bk_file "$dir")"
    mkdir -p "$dir" || return 1
    if [[ -f "$f" ]] && ! jq -e 'type == "object"' "$f" >/dev/null 2>&1; then
        echo "error: $f is not a valid JSON object — refusing to modify it" >&2
        return 1
    fi
    [[ -f "$f" ]] || ( umask 077; echo '{}' > "$f" )
    current="$(om_bk_default_name "$dir")"
    # Which entry is this machine's server? The named one when it is a local server; else the one
    # already flagged managed (its port may have changed); else a local entry at this very endpoint;
    # else a new entry. The seeded "default" is never adopted by endpoint — it is folded in below.
    name="$(jq -r --arg p "$pref" --arg ep "$ep" '
        def loop: (. // "" | ascii_downcase) as $e
            | ($e | test("^[a-z]+://([^/@]*@)?(localhost|host\\.docker\\.internal|127(\\.[0-9]{1,3}){3}|\\[::1\\])([:/?#]|$)"));
        def norm: (. // "") | sub("/+$"; "") | ascii_downcase;
        def managed: (.managed // "") == "local";
        [to_entries[] | select((.value | type) == "object")] as $e
        | ($e | map(select((.key | ascii_downcase) != "default" and .key != $p))) as $o
        | (($e | map(select(.key == $p)) | .[0]) // null) as $named
        | if $named != null and ($named.value | managed or (.endpoint | loop)) then $p
          elif ($o | map(select(.value | managed)) | length) > 0 then ($o | map(select(.value | managed)) | .[0].key)
          elif ($o | map(select((.value.endpoint | loop) and ((.value.endpoint | norm) == ($ep | norm)))) | length) > 0
               then ($o | map(select((.value.endpoint | loop) and ((.value.endpoint | norm) == ($ep | norm)))) | .[0].key)
          elif $named != null then "!not-a-local-server!"
          else $p end' "$f")" || return 1
    if [[ "$name" == "!not-a-local-server!" ]]; then
        echo "error: backend '$pref' exists and is not a local server; pick another --name" >&2
        return 1
    fi
    case "$mk" in
        yes) take=true ;;
        no) take=false ;;
        *)  if [[ -z "$current" || "$current" == "$name" ]]; then take=true
            elif [[ "$(om_bk_field "$dir" "$current" managed)" == local ]]; then take=true; fi ;;
    esac
    # The seeded backend literally named "default" that points at this very server IS this
    # server: fold it in (model, cap, nickname, gateway, key); the managed entry takes over.
    local fold=false seeded_ep
    seeded_ep="$(om_bk_field "$dir" default endpoint)"
    if [[ "$(printf '%s' "$name" | tr '[:upper:]' '[:lower:]')" != default && -n "$seeded_ep" \
          && "$(printf '%s' "${seeded_ep%/}" | tr '[:upper:]' '[:lower:]')" == "$(printf '%s' "${ep%/}" | tr '[:upper:]' '[:lower:]')" ]]; then
        fold=true
        if [[ -z "$key" && -z "$(om_secret_get "$dir/backend-secrets.json" "$name")" ]]; then
            local seeded_key; seeded_key="$(om_secret_get "$dir/backend-secrets.json" default)"
            [[ -n "$seeded_key" ]] && { om_secret_set "$dir/backend-secrets.json" "$name" "$seeded_key" || return 1; }
        fi
        [[ "$current" == default ]] && current="$name"
    fi
    if [[ -n "$key" ]]; then om_secret_set "$dir/backend-secrets.json" "$name" "$key" || return 1; fi
    local flagname=""
    if [[ "$take" == true ]]; then flagname="$name"; elif [[ -n "$current" ]]; then flagname="$current"; fi
    _om_bk_jq_write "$f" --arg n "$name" --arg ep "$ep" --arg m "$model" --argjson c "${ctx:-0}" --arg fl "$flagname" --argjson fold "$fold" \
        '(if $fold then (.default as $d | .[$n] = (((.[$n] // {}) | if type == "object" then . else {} end)
              + ($d | with_entries(select(.key as $k | ["default_model", "context_size", "nickname", "web_gateway"] | index($k))))
              + ((.[$n] // {}) | if type == "object" then . else {} end))
              | del(.default)) else . end)
         | .[$n] = (((.[$n] // {}) | if type == "object" then . else {} end)
                  + {name: $n, endpoint: $ep, is_local: true, managed: "local"}
                  + {provider_type: (.[$n].provider_type // "openai-compat")}
                  + (if $m != "" then {default_model: $m} else {} end)
                  + (if $c > 0 then {context_size: $c} else {} end)
                  | del(.api_key))
         | (if $fl != "" then ($fl as $n | '"$_OM_BK_FLAG"') else . end)' || return 1
    om_bk_mirror "$dir"
}

# om_bk_managed_name <dir> -> the backend flagged managed: "local" (this machine's own server), or
# nothing. om_bk_managed_key prints that backend's key (never echo it).
om_bk_managed_name() {
    local f; f="$(om_bk_file "$1")"
    [[ -f "$f" ]] || return 0
    jq -r '[to_entries[] | select((.value | type) == "object" and (.value.managed // "") == "local") | .key][0] // empty' "$f" 2>/dev/null || true
}
om_bk_managed_key() {
    local dir="$1" n
    n="$(om_bk_managed_name "$dir")"
    [[ -n "$n" ]] || return 0
    om_secret_get "$dir/backend-secrets.json" "$n"
}

# om_bk_set_managed_key <settings.json> <key>
# Stores this machine's server key (rotation / first generation) on the managed local backend —
# never on the default backend when that is a relay. With no managed backend yet: a loopback (or
# absent) default is adopted as the managed one; otherwise a "local" backend is created.
om_bk_set_managed_key() {
    local settings="$1" key="$2" dir n dn port
    dir="$(dirname "$settings")"
    n="$(om_bk_managed_name "$dir")"
    if [[ -n "$n" ]]; then
        om_secret_set "$dir/backend-secrets.json" "$n" "$key" || return 1
        om_bk_mirror "$dir"
        return 0
    fi
    dn="$(om_bk_default_name "$dir")"
    if [[ -z "$dn" ]] || om_bk_is_loopback "$(om_bk_field "$dir" "$dn" endpoint)"; then
        om_default_key_set "$settings" "$key"
        return
    fi
    port=7474
    [[ -f "$settings" ]] && port="$(jq -r '.inference.port // 7474' "$settings" 2>/dev/null || echo 7474)"
    om_bk_ensure_managed "$dir" local "http://127.0.0.1:${port}" "" "" "$key" auto
}

# The default backend's key: its secret, else (pre-migration) settings.json llm.api_key, else
# the legacy "default" secret. Never printed except by this getter (callers must not echo it).
om_default_key_get() { # <settings.json>
    local settings="$1" dir name key=""
    dir="$(dirname "$settings")"
    name="$(om_bk_default_name "$dir")"
    [[ -n "$name" ]] && key="$(om_secret_get "$dir/backend-secrets.json" "$name")"
    [[ -n "$key" ]] || { [[ -f "$settings" ]] && key="$(jq -r '.llm.api_key // empty' "$settings" 2>/dev/null || true)"; }
    [[ -n "$key" ]] || key="$(om_secret_get "$dir/backend-secrets.json" default)"
    printf '%s' "$key"
}

# Stores the default backend's key (creating the default backend when there is none), removes a
# plaintext llm.api_key from settings.json, and refreshes the compat mirror.
om_default_key_set() { # <settings.json> <key>
    local settings="$1" key="$2" dir
    dir="$(dirname "$settings")"
    om_bk_set_key "$dir" "$key" >/dev/null || return 1
    om_bk_mirror "$dir"
}
