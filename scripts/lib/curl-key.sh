#!/usr/bin/env bash
# ──────────────────────────────────────────────────────────────────────────────
# OpenMono.ai — curl with a bearer key that never reaches the command line.
#
# `curl -H "Authorization: Bearer $key"` puts the key in argv, which `ps` and
# /proc/<pid>/cmdline show to every user on the machine for as long as curl runs.
# om_bearer_curl hands the header to curl as a config on stdin (`curl -K -`)
# instead; printf is a shell builtin, so the key is never an argument of any
# process. Sourceable, no side effects, no dependencies beyond curl.
#
#   om_bearer_curl <key> <curl args...>     (an empty key sends no header)
#
# curl's stdin carries the config, so callers cannot also use `-d @-` / `-T -`.
# ──────────────────────────────────────────────────────────────────────────────

om_bearer_curl() {
    local key="${1:-}"
    shift || true
    if [[ -z "$key" ]]; then
        curl "$@"
        return
    fi
    # Escape for a curl config file's quoted string.
    key="${key//\\/\\\\}"
    key="${key//\"/\\\"}"
    key="${key//$'\n'/}"
    printf 'header = "Authorization: Bearer %s"\n' "$key" | curl -K - "$@"
}
