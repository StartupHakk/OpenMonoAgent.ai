#!/usr/bin/env bash
# ──────────────────────────────────────────────────────────────────────────────
# OpenMono.ai — shared port defaults and gateway-port helpers.
#
# Sourceable, no side effects. This is the single source of truth for the web
# gateway (Caddy) port default used by the shell side of the product; docker
# compose cannot source shell, so docker/docker-compose.yml keeps its own
# ${GATEWAY_PORT:-47480} literal which MUST stay in sync with
# OM_GATEWAY_PORT_DEFAULT below.
# ──────────────────────────────────────────────────────────────────────────────

OM_GATEWAY_PORT_DEFAULT=47480
OM_GATEWAY_PORT_LEGACY=7480

# Interface the gateway publishes on. Loopback by default: the gateway is not
# reachable from the LAN unless GATEWAY_BIND is set (e.g. 0.0.0.0 for a box that
# serves other machines directly). docker-compose.yml keeps its own
# ${GATEWAY_BIND:-127.0.0.1} literal which MUST stay in sync with this value.
OM_GATEWAY_BIND_DEFAULT=127.0.0.1

# Interface the Docker llama-server publishes on. Loopback by default, like the
# gateway; INFERENCE_BIND=0.0.0.0 in docker/.env serves other machines directly.
# docker-compose.yml keeps its own ${INFERENCE_BIND:-127.0.0.1} literal which
# MUST stay in sync with this value.
OM_INFERENCE_BIND_DEFAULT=127.0.0.1

# om_inference_bind <env_file> -> INFERENCE_BIND from that env file, else loopback.
om_inference_bind() {
    local env_file="${1:-}" val=""
    if [[ -f "$env_file" ]]; then
        val="$(sed -n 's/^INFERENCE_BIND=//p' "$env_file" 2>/dev/null | head -1 || true)"
        val="${val%\"}"; val="${val#\"}"
    fi
    printf '%s' "${val:-$OM_INFERENCE_BIND_DEFAULT}"
    return 0
}

# om_gateway_bind <env_file> -> GATEWAY_BIND from that env file, else the
# loopback default. Never prints empty.
om_gateway_bind() {
    local env_file="${1:-}" val=""
    if [[ -f "$env_file" ]]; then
        val="$(sed -n 's/^GATEWAY_BIND=//p' "$env_file" 2>/dev/null | head -1 || true)"
        val="${val%\"}"; val="${val#\"}"
    fi
    printf '%s' "${val:-$OM_GATEWAY_BIND_DEFAULT}"
    return 0
}

# om_gateway_bridge_bind <os> <bridge_gateway_ip> -> second publish address.
# Containers started with plain `docker run` (the editor extension) reach the
# gateway as host.docker.internal:<port>. Docker Desktop (macOS/Windows) routes
# that name to the host's loopback, so the loopback publish is enough. On Linux
# the name resolves to the docker bridge gateway IP, which a loopback-only
# publish does not serve — so Linux also publishes on that IP (still not the
# LAN). Prints the loopback default (a duplicate publish compose collapses)
# when no usable Linux bridge IP is given.
om_gateway_bridge_bind() {
    local os="${1:-}" ip="${2:-}"
    if [[ "$os" == "Linux" && "$ip" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]]; then
        printf '%s' "$ip"
    else
        printf '%s' "$OM_GATEWAY_BIND_DEFAULT"
    fi
    return 0
}

# Print the raw GATEWAY_PORT value from an env file, or empty when the file is
# missing or the key is absent. Values may be quoted (strata.env style).
om_env_gateway_port_raw() {
    local env_file="${1:-}" val=""
    [[ -f "$env_file" ]] || return 0
    val="$(sed -n 's/^GATEWAY_PORT=//p' "$env_file" 2>/dev/null | head -1 || true)"
    val="${val%\"}"; val="${val#\"}"
    printf '%s' "$val"
    return 0
}

# om_gateway_port <env_file>  -> GATEWAY_PORT from that env file, else the
# shared default. Never prints empty.
om_gateway_port() {
    local val
    val="$(om_env_gateway_port_raw "${1:-}")"
    printf '%s' "${val:-$OM_GATEWAY_PORT_DEFAULT}"
    return 0
}

# om_host_probe_url <url> -> same URL with the host 'host.docker.internal'
# rewritten to '127.0.0.1' (scheme, port and path preserved); any other host
# (localhost, a remote host, ...) is returned unchanged. web.gateway is written
# for containers, but status/post-setup probes run on the host where that name
# usually does not resolve — the original URL stays in user-facing messages.
om_host_probe_url() {
    local url="${1:-}"
    local scheme="" rest="$url" host port="" path=""
    [[ -n "$url" ]] || return 0
    if [[ "$url" == *"://"* ]]; then
        scheme="${url%%://*}"; rest="${url#*://}"
    fi
    if [[ "$rest" == */* ]]; then path="/${rest#*/}"; rest="${rest%%/*}"; fi
    if [[ "$rest" == *:* ]]; then host="${rest%:*}"; port="${rest##*:}"; else host="$rest"; fi
    [[ "$host" == "host.docker.internal" ]] && host="${OM_GATEWAY_PROBE_HOST:-127.0.0.1}"
    printf '%s' "${scheme:+$scheme://}${host}${port:+:$port}${path:+$path}"
    return 0
}

# One-time migration of a stale settings.json .web.gateway URL. Rewrites the
# port ONLY when all of:
#   * the host is localhost, 127.0.0.1, or host.docker.internal (a local URL),
#   * the port is exactly the legacy port (OM_GATEWAY_PORT_LEGACY),
#   * the effective gateway port differs from it.
# Everything else (custom port, remote host, absent/empty key) is untouched.
#
# om_migrate_web_gateway <settings.json> <effective_port> [--check]
# Prints a single status token:
#   migrated:<old> -> <new> | unchanged:<reason> | error:<reason>
# With --check it reports what would happen without writing the file.
om_migrate_web_gateway() {
    local settings="${1:-}" eff="${2:-}" mode="${3:-}"
    [[ -n "$settings" && -n "$eff" ]] || { echo "error:usage"; return 0; }
    [[ -f "$settings" ]] || { echo "unchanged:no-key"; return 0; }
    command -v jq >/dev/null 2>&1 || { echo "error:jq-missing"; return 0; }

    local url
    url="$(jq -r '.web.gateway // empty' "$settings" 2>/dev/null || true)"
    [[ -n "$url" ]] || { echo "unchanged:no-key"; return 0; }

    # scheme://host[:port][/path...] (scheme optional defensively)
    local scheme="" rest="$url" host port="" path=""
    if [[ "$url" == *"://"* ]]; then
        scheme="${url%%://*}"; rest="${url#*://}"
    fi
    if [[ "$rest" == */* ]]; then path="/${rest#*/}"; rest="${rest%%/*}"; fi
    if [[ "$rest" == *:* ]]; then host="${rest%:*}"; port="${rest##*:}"; else host="$rest"; fi

    [[ "$port" == "$OM_GATEWAY_PORT_LEGACY" ]] || { echo "unchanged:other-port"; return 0; }
    [[ "$eff" != "$OM_GATEWAY_PORT_LEGACY" ]] || { echo "unchanged:already-effective"; return 0; }
    case "$host" in
        localhost|127.0.0.1|host.docker.internal) ;;
        *) echo "unchanged:remote-host"; return 0 ;;
    esac

    local new="${scheme:+$scheme://}${host}:${eff}${path:+$path}"
    echo "migrated:${url} -> ${new}"
    [[ "$mode" == "--check" ]] && return 0

    local tmp
    tmp="$(mktemp "${settings}.tmp.XXXXXX")" || { echo "error:tmp"; return 0; }
    if jq --arg v "$new" '.web = (.web // {}) | .web.gateway = $v' "$settings" > "$tmp" 2>/dev/null; then
        mv "$tmp" "$settings"
        chmod 0600 "$settings" 2>/dev/null || true
    else
        rm -f "$tmp"
        echo "error:jq-failed"
    fi
    return 0
}

# om_tcp_port_busy <port> -> 0 when something is listening, 1 when it looks free.
# Tests set OM_MOCK_BUSY_PORTS to a comma-separated list (empty = nothing busy)
# and skip the live probe. Without `ss`, the port is treated as busy so a
# migration does not move it on a guess.
om_tcp_port_busy() {
    local port="${1:-}"
    [[ "$port" =~ ^[0-9]+$ ]] || return 0
    if [[ -n "${OM_MOCK_BUSY_PORTS+x}" ]]; then
        case ",${OM_MOCK_BUSY_PORTS}," in
            *,"$port",*) return 0 ;;
        esac
        return 1
    fi
    if ! command -v ss >/dev/null 2>&1; then
        return 0
    fi
    if ss -ltnH 2>/dev/null | awk '{print $4}' | grep -qE "[:.]${port}$"; then
        return 0
    fi
    return 1
}

# Move docker/.env GATEWAY_PORT off OM_GATEWAY_PORT_LEGACY onto
# OM_GATEWAY_PORT_DEFAULT when that port is free. A custom port is left alone.
# OPENMONO_GATEWAY_PORT set (even to the legacy port) is an explicit pin and is left alone.
#
# om_migrate_gateway_port_env <env file> [--check]
# Prints: migrated:<old> -> <new> | unchanged:<reason> | error:<reason>
om_migrate_gateway_port_env() {
    local env_file="${1:-}" mode="${2:-}" cur
    [[ -n "$env_file" ]] || { echo "error:usage"; return 0; }
    [[ -f "$env_file" ]] || { echo "unchanged:no-env"; return 0; }
    cur="$(om_env_gateway_port_raw "$env_file")"
    [[ "$cur" == "$OM_GATEWAY_PORT_LEGACY" ]] || { echo "unchanged:not-legacy"; return 0; }
    if [[ -n "${OPENMONO_GATEWAY_PORT:-}" ]]; then
        echo "unchanged:explicit"
        return 0
    fi
    if om_tcp_port_busy "$OM_GATEWAY_PORT_DEFAULT"; then
        echo "unchanged:target-busy"
        return 0
    fi
    echo "migrated:${cur} -> ${OM_GATEWAY_PORT_DEFAULT}"
    [[ "$mode" == "--check" ]] && return 0
    local tmp
    tmp="$(mktemp "${env_file}.tmp.XXXXXX")" || { echo "error:tmp"; return 0; }
    grep -v '^GATEWAY_PORT=' "$env_file" > "$tmp" 2>/dev/null || true
    printf 'GATEWAY_PORT=%s\n' "$OM_GATEWAY_PORT_DEFAULT" >> "$tmp"
    mv "$tmp" "$env_file"
    chmod 0600 "$env_file" 2>/dev/null || true
    return 0
}

# Rewrite one URL's port when it is a local gateway still on the legacy port.
# Prints the new URL, or nothing when the URL should be left alone.
om_rewrite_legacy_gateway_url() {
    local url="${1:-}" eff="${2:-}"
    [[ -n "$url" && -n "$eff" ]] || return 0
    [[ "$eff" != "$OM_GATEWAY_PORT_LEGACY" ]] || return 0
    local scheme="" rest="$url" host port="" path=""
    if [[ "$url" == *"://"* ]]; then
        scheme="${url%%://*}"; rest="${url#*://}"
    fi
    if [[ "$rest" == */* ]]; then path="/${rest#*/}"; rest="${rest%%/*}"; fi
    if [[ "$rest" == *:* ]]; then host="${rest%:*}"; port="${rest##*:}"; else host="$rest"; fi
    [[ "$port" == "$OM_GATEWAY_PORT_LEGACY" ]] || return 0
    case "$host" in
        localhost|127.0.0.1|host.docker.internal) ;;
        *) return 0 ;;
    esac
    printf '%s' "${scheme:+$scheme://}${host}:${eff}${path:+$path}"
}

# om_migrate_backends_gateway <backends.json> <effective_port> [--check]
# Rewrites each backend's web_gateway when it is a local URL on the legacy port.
# Prints migrated:<count> or unchanged:<reason>.
om_migrate_backends_gateway() {
    local file="${1:-}" eff="${2:-}" mode="${3:-}"
    [[ -n "$file" && -n "$eff" ]] || { echo "error:usage"; return 0; }
    [[ -f "$file" ]] || { echo "unchanged:no-file"; return 0; }
    command -v jq >/dev/null 2>&1 || { echo "error:jq-missing"; return 0; }
    [[ "$eff" != "$OM_GATEWAY_PORT_LEGACY" ]] || { echo "unchanged:already-effective"; return 0; }
    local name url new n=0
    local -a names=() urls=()
    while IFS=$'\t' read -r name url; do
        [[ -n "$name" && -n "$url" ]] || continue
        new="$(om_rewrite_legacy_gateway_url "$url" "$eff")"
        [[ -n "$new" && "$new" != "$url" ]] || continue
        names+=("$name")
        urls+=("$new")
        n=$((n + 1))
    done < <(jq -r 'to_entries[] | select((.value | type) == "object" and (.value.web_gateway | type) == "string") | [.key, .value.web_gateway] | @tsv' "$file" 2>/dev/null || true)
    if [[ "$n" -eq 0 ]]; then
        echo "unchanged:none"
        return 0
    fi
    echo "migrated:${n}"
    [[ "$mode" == "--check" ]] && return 0
    local i tmp
    tmp="$(mktemp "${file}.tmp.XXXXXX")" || { echo "error:tmp"; return 0; }
    cp "$file" "$tmp" || { rm -f "$tmp"; echo "error:tmp"; return 0; }
    for ((i = 0; i < n; i++)); do
        if ! jq --arg n "${names[$i]}" --arg v "${urls[$i]}" '.[$n].web_gateway = $v' "$tmp" > "${tmp}.next"; then
            rm -f "$tmp" "${tmp}.next"
            echo "error:jq-failed"
            return 0
        fi
        mv "${tmp}.next" "$tmp"
    done
    mv "$tmp" "$file"
    chmod 0600 "$file" 2>/dev/null || true
    return 0
}

# True when our own openmono-gateway container is already running and publishing
# the requested host port, so re-running setup gateway/search/scraper reuses it
# instead of treating our own listener as a port conflict.
om_gateway_holds_port() {
    local want="${1:-}"
    [[ "$want" =~ ^[0-9]+$ ]] || return 1
    command -v docker >/dev/null 2>&1 || return 1
    docker port openmono-gateway 8080/tcp 2>/dev/null | grep -qE ":${want}$"
}

# om_select_gateway_port
# Picks the host port for the Caddy gateway. Honors OPENMONO_GATEWAY_PORT
# (pinned) or GATEWAY_PORT (default OM_GATEWAY_PORT_DEFAULT). Reuses the port
# when our own openmono-gateway container already holds it. When unpinned and
# busy, scans the next 20 ports for a free one.
om_select_gateway_port() {
    local explicit="${OPENMONO_GATEWAY_PORT:-}"
    local desired="${explicit:-${GATEWAY_PORT:-${OM_GATEWAY_PORT_DEFAULT:-47480}}}"
    local p
    if ! [[ "$desired" =~ ^[0-9]+$ ]]; then
        printf '[gateway] Gateway port %s is not a number. Set OPENMONO_GATEWAY_PORT.\n' "'${desired}'" >&2
        return 1
    fi
    if om_gateway_holds_port "$desired" || ! om_tcp_port_busy "$desired"; then
        printf '%s\n' "$desired"
        return 0
    fi
    if [[ -n "$explicit" ]]; then
        printf '[gateway] Gateway port %s is already in use. Set OPENMONO_GATEWAY_PORT to a free port.\n' "$desired" >&2
        return 1
    fi
    for ((p = desired + 1; p <= desired + 20; p++)); do
        if ! om_tcp_port_busy "$p"; then
            printf '[gateway] Gateway port %s is already in use. Using %s. Set OPENMONO_GATEWAY_PORT to choose one.\n' "$desired" "$p" >&2
            printf '%s\n' "$p"
            return 0
        fi
    done
    printf '[gateway] Gateway port %s is already in use and nothing in %s-%s is free. Set OPENMONO_GATEWAY_PORT.\n' "$desired" "$((desired + 1))" "$((desired + 20))" >&2
    return 1
}
