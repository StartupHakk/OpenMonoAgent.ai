#!/usr/bin/env bash
# The agent's API key must never be placed in a container's environment: anything
# passed with -e / compose `environment` is readable with `docker inspect`. The agent
# reads its keys from the bind-mounted data directory, and llama-server and the
# gateway read the inference key from a compose secret file.
# Self-contained: static checks on the launcher and compose files only.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
pass=0; fail=0
ok()  { echo "ok   - $*"; pass=$((pass + 1)); }
bad() { echo "FAIL - $*"; fail=$((fail + 1)); }

COMPOSE="$REPO_DIR/docker/docker-compose.yml"
LAUNCHER="$REPO_DIR/openmono"

# Compose: no environment entry assigns the agent key.
if grep -nE '^[[:space:]]*-[[:space:]]*OPENMONO_API_KEY=' "$COMPOSE" >/dev/null; then
    bad "docker-compose.yml puts OPENMONO_API_KEY in a container environment"
else
    ok "docker-compose.yml does not put OPENMONO_API_KEY in a container environment"
fi

# Compose: the inference key is a secret file, never a container environment value.
if grep -nE '^[[:space:]]*-[[:space:]]*LLAMA_API_KEY=' "$COMPOSE" >/dev/null; then
    bad "docker-compose.yml puts LLAMA_API_KEY in a container environment"
else
    ok "docker-compose.yml does not put LLAMA_API_KEY in a container environment"
fi
if grep -q '{\$LLAMA_API_KEY}' "$REPO_DIR/docker/Caddyfile"; then
    bad "Caddyfile reads the key from the environment"
else
    ok "Caddyfile does not read the key from the environment"
fi

# Launcher: never exports the key from settings.json into the environment it hands to compose.
if grep -nE 'export[[:space:]]+OPENMONO_API_KEY' "$LAUNCHER" >/dev/null; then
    bad "launcher exports OPENMONO_API_KEY"
else
    ok "launcher does not export OPENMONO_API_KEY"
fi

# The agent service still mounts the data directory it reads settings.json from.
if grep -qE '^[[:space:]]*-[[:space:]]*\$\{HOME\}/\.openmono:/home/agent/\.openmono' "$COMPOSE"; then
    ok "agent service mounts the data directory (settings.json / backend-secrets.json)"
else
    bad "agent service no longer mounts the data directory"
fi

echo ""
echo "pass=$pass fail=$fail"
[[ "$fail" -eq 0 ]] || exit 1
