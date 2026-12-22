#!/usr/bin/env bash
set -euo pipefail

RED='\033[0;31m'
GREEN='\033[0;32m'
NC='\033[0m'

echo "OpenMono.ai Health Check"
echo "========================"

# Backend-aware endpoints: Strata serves host-native :7474/v1 (Linux default),
# the legacy llama.cpp path also serves :7474. Marker lives in docker/.env;
# settings.json inference.port is the desired state and wins when present.
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ENV_FILE="$SCRIPT_DIR/../docker/.env"
# shellcheck source=scripts/lib/curl-key.sh
source "$SCRIPT_DIR/lib/curl-key.sh"
SETTINGS="$(_omc="$HOME/.openmono-config"; [[ -f "$_omc/settings.json" ]] || _omc="$HOME/.openmono"; printf %s "$_omc")/settings.json"
SETTINGS_PORT=""
if command -v jq &>/dev/null && [[ -f "$SETTINGS" ]]; then
    SETTINGS_PORT="$(jq -r '.inference.port // empty' "$SETTINGS" 2>/dev/null || true)"
fi
BACKEND="$(grep '^INFERENCE_BACKEND=' "$ENV_FILE" 2>/dev/null | cut -d= -f2- | tr -d '[:space:]' || true)"
PORT="$(grep '^INFERENCE_PORT=' "$ENV_FILE" 2>/dev/null | cut -d= -f2- | tr -d '[:space:]' || true)"
[[ -n "$PORT" ]] || PORT="$(grep '^STRATA_PORT=' "$ENV_FILE" 2>/dev/null | cut -d= -f2- | tr -d '[:space:]' || true)"
[[ -n "$PORT" ]] || PORT="$(grep '^LLAMA_PORT=' "$ENV_FILE" 2>/dev/null | cut -d= -f2- | tr -d '[:space:]' || true)"
PORT="${SETTINGS_PORT:-${PORT:-7474}}"
if [[ -f "$HOME/.openmono/rtx3060-12gb.env" ]] && grep -q '^RTX3060_PROFILE=1$' "$HOME/.openmono/rtx3060-12gb.env"; then
    BACKEND="strata"
fi
if [[ "$BACKEND" == "glimmer" ]]; then
    BACKEND="glimmer"
    LABEL="glimmer"
elif [[ "$BACKEND" == "strata" ]] || [[ -z "$BACKEND" && -f "$HOME/.openmono/strata.env" ]]; then
    BACKEND="strata"
    LABEL="strata"
else
    BACKEND="llama"
    LABEL="llama-server"
fi

# curl against the backend, adding the shared API key when one is set. Strata
# gates /props and /v1/models behind it (llama uses the same LLAMA_API_KEY).
hc_curl() {
    local key
    key="$(grep '^LLAMA_API_KEY=' "$ENV_FILE" 2>/dev/null | cut -d= -f2- | tr -d '[:space:]' || true)"
    om_bearer_curl "$key" "$@"
}

# Check inference backend
echo -n "$LABEL (localhost:$PORT): "
if hc_curl -sf "http://localhost:$PORT/health" &>/dev/null; then
    echo -e "${GREEN}HEALTHY${NC}"
else
    echo -e "${RED}UNREACHABLE${NC}"
fi
if [[ "$BACKEND" == "glimmer" ]] && { [[ -f "$HOME/.openmono/glimmer-gpu1.pid" ]] || \
    { command -v docker &>/dev/null && docker ps -a --format '{{.Names}}' 2>/dev/null | grep -qx llama-server-glimmer-gpu1; }; }; then
    PORT2=$((PORT + 10))
    echo -n "$LABEL GPU 1 (localhost:$PORT2): "
    if hc_curl -sf "http://localhost:$PORT2/health" &>/dev/null; then
        echo -e "${GREEN}HEALTHY${NC}"
    else
        echo -e "${RED}UNREACHABLE${NC}"
    fi
fi

# Check Docker containers
echo ""
echo "Docker containers:"
docker compose -f "$(dirname "$0")/../docker/docker-compose.yml" ps 2>/dev/null || echo "  (not running)"

# Check model actually loaded in the running server
echo ""
echo -n "Model loaded: "
if [[ "$BACKEND" == "llama" ]]; then
    PROPS=$(hc_curl -sf "http://localhost:$PORT/props" 2>/dev/null)
    if [ -n "$PROPS" ]; then
        # Prefer model_alias (set by --alias flag), fall back to model_path basename
        MODEL_NAME=$(echo "$PROPS" | python3 -c "import sys,json; d=json.load(sys.stdin); print(d.get('model_alias') or d.get('model_path','').split('/')[-1].replace('.gguf','') or '')" 2>/dev/null)
        if [ -n "$MODEL_NAME" ]; then
            echo -e "${GREEN}${MODEL_NAME}${NC}"
        else
            echo -e "${GREEN}Loaded${NC} (model name not in /props response)"
        fi
    else
        MODELS=""
    fi
fi
if [[ "$BACKEND" == "strata" || "$BACKEND" == "glimmer" ]] || [[ -z "${MODEL_NAME:-}" && -z "${PROPS:-}" ]]; then
    # OpenAI-compatible /v1/models endpoint (both backends serve it)
    MODELS=$(hc_curl -sf "http://localhost:$PORT/v1/models" 2>/dev/null || true)
    if [ -n "$MODELS" ]; then
        MODEL_NAME=$(echo "$MODELS" | python3 -c "import sys,json; d=json.load(sys.stdin); print(d['data'][0]['id'] if d.get('data') else '')" 2>/dev/null)
        if [ -n "$MODEL_NAME" ]; then
            echo -e "${GREEN}${MODEL_NAME}${NC} (via /v1/models)"
        else
            echo -e "${GREEN}Loaded${NC} (model name not in /v1/models response)"
        fi
    else
        echo -e "${RED}Server not reachable — cannot confirm model${NC}"
    fi
fi

# Check code-review-graph
echo -n "code-review-graph: "
if command -v code-review-graph &>/dev/null; then
    VERSION=$(code-review-graph --version 2>/dev/null || echo "unknown")
    echo -e "${GREEN}Installed${NC} ($VERSION)"

    # Check if graph database exists
    GRAPH_DB="$HOME/.openmono/graph-db"
    echo -n "  Graph database: "
    if [ -d "$GRAPH_DB" ] && [ -n "$(ls -A "$GRAPH_DB" 2>/dev/null)" ]; then
        echo -e "${GREEN}Built${NC}"
    else
        echo -e "${RED}Not built${NC} — run: ./scripts/setup-graph.sh"
    fi
else
    echo -e "${RED}Not installed${NC} — run: pip3 install code-review-graph"
fi
