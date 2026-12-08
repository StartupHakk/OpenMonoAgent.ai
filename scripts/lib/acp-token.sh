#!/usr/bin/env bash
# Per-port ACP token directory for host clients.
#
# The agent writes acp.token (0600) on every start. Host clients (the editor
# extension, acp-smoke.sh) read ~/.local/state/openmono/acp/port-<port>/acp.token
# ($XDG_STATE_HOME when set). A container only reaches that directory when the
# launcher bind-mounts it at /run/openmono/acp and sets OPENMONO_ACP_TOKEN_DIR
# to the mount. The token value is never passed on the command line or in the
# environment. The directory stays 0700; this helper does not create the file
# and does not loosen its mode — the agent creates it 0600.
#
# Sourceable, no side effects until a prepare function is called.

# Container path launchers mount the host directory onto. Matches
# AcpAuthToken.ContainerMountPath.
OM_ACP_CONTAINER_DIR=/run/openmono/acp
OM_ACP_DEFAULT_PORT=7475

om_acp_state_root() {
    local root="${XDG_STATE_HOME:-$HOME/.local/state}"
    printf '%s/openmono/acp' "$root"
}

# om_acp_token_dir <port> -> host directory for that published port.
om_acp_token_dir() {
    printf '%s/port-%s' "$(om_acp_state_root)" "$1"
}

# om_acp_prepare_token_dir <port>
# Create the directory 0700 (so Docker does not create the mount source as root)
# and remove a token left by a previous run. Prints the directory. Does not
# create acp.token and does not change a file's mode to anything wider than
# what the agent writes.
om_acp_prepare_token_dir() {
    local port="$1" dir
    [[ "$port" =~ ^[0-9]+$ ]] || return 1
    dir="$(om_acp_token_dir "$port")"
    mkdir -p "$dir" || return 1
    chmod 700 "$dir" || return 1
    if [[ -e "$dir/acp.token" && ! -f "$dir/acp.token" ]]; then
        echo "error: $dir/acp.token exists and is not a file" >&2
        return 1
    fi
    rm -f "$dir/acp.token" || return 1
    printf '%s' "$dir"
}

# om_acp_only_port [agent args...]
# Prints the published ACP port when the args start an ACP-only server
# (bare --acp-only or --acp-only true). Prints nothing when the flag is absent
# or --acp-only false. --acp-port N selects the port (default 7475).
# Returns 1 when --acp-port is not a TCP port.
om_acp_only_port() {
    local acp_only=0 port="$OM_ACP_DEFAULT_PORT" a p
    while [[ $# -gt 0 ]]; do
        a="$1"
        shift
        case "$a" in
            --acp-only)
                if [[ "${1:-}" == "true" ]]; then
                    acp_only=1
                    shift
                elif [[ "${1:-}" == "false" ]]; then
                    acp_only=0
                    shift
                else
                    acp_only=1
                fi
                ;;
            --acp-only=true) acp_only=1 ;;
            --acp-only=false) acp_only=0 ;;
            --acp-port)
                p="${1:-}"
                [[ "$p" =~ ^[0-9]+$ ]] || return 1
                port="$p"
                shift
                ;;
            --acp-port=*)
                p="${a#--acp-port=}"
                [[ "$p" =~ ^[0-9]+$ ]] || return 1
                port="$p"
                ;;
        esac
    done
    [[ "$acp_only" == 1 ]] || return 0
    if [[ "$port" -lt 1 || "$port" -gt 65535 ]]; then
        return 1
    fi
    printf '%s' "$port"
}

# om_acp_docker_args <port>
# Prepare the host directory and print the docker arguments that publish the
# port on loopback and mount that directory into this container only. One
# argument per line. Never prints a token.
om_acp_docker_args() {
    local port="$1" dir
    dir="$(om_acp_prepare_token_dir "$port")" || return 1
    printf '%s\n' \
        -p "127.0.0.1:${port}:${port}" \
        -v "${dir}:${OM_ACP_CONTAINER_DIR}" \
        -e "OPENMONO_ACP_TOKEN_DIR=${OM_ACP_CONTAINER_DIR}" \
        -e "HOST_ACP_PORT=${port}"
}
