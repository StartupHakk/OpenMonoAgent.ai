#!/usr/bin/env bash
# acp-smoke.sh — Docker-based end-to-end smoke test for the OpenMono ACP agent.
#
# Builds (or assumes) the openmono-agent:latest image (the tag scripts/install.sh
# produces; openmono/agent:latest is accepted when that is the image on disk),
# launches a container with the current working tree mounted at /workspace, then asserts:
#   - GET /api/v1/discovery returns 200 and the host_workspace matches $PWD
#   - <workspace>/.openmono/agent.lock appears with the right port
#   - POST /api/v1/sessions returns a session_id
#   - GET /api/v1/sessions/{id} returns 200
#   - POST /api/v1/sessions/{id}/turn streams at least a `done` SSE event
#
# Usage:
#   public/scripts/acp-smoke.sh
#
# Env:
#   OPENMONO_IMAGE   image tag to use (default: openmono-agent:latest, or an
#                    already-built openmono/agent:latest when that is the only one)
#   ACP_PORT         override the picked host port (default: ephemeral)

set -euo pipefail

WORKSPACE="${PWD}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"

if ! command -v docker >/dev/null 2>&1; then
  echo "docker is not on PATH" >&2
  exit 2
fi
if ! docker info >/dev/null 2>&1; then
  echo "docker daemon is not reachable" >&2
  exit 2
fi

# The installer tags openmono-agent:latest. An older checkout used
# openmono/agent:latest. Honor OPENMONO_IMAGE, else prefer the installer tag
# when it is already present, else the legacy tag, else build the installer tag.
if [[ -n "${OPENMONO_IMAGE:-}" ]]; then
  IMAGE="$OPENMONO_IMAGE"
elif docker image inspect openmono-agent:latest >/dev/null 2>&1; then
  IMAGE="openmono-agent:latest"
elif docker image inspect openmono/agent:latest >/dev/null 2>&1; then
  IMAGE="openmono/agent:latest"
else
  IMAGE="openmono-agent:latest"
fi

if [[ -z "${OPENMONO_SKIP_BUILD:-}" ]]; then
  if [[ -f "$REPO_DIR/docker/Dockerfile.agent" ]]; then
    echo ">> docker build -f $REPO_DIR/docker/Dockerfile.agent -t $IMAGE $REPO_DIR"
    docker build -f "$REPO_DIR/docker/Dockerfile.agent" -t "$IMAGE" "$REPO_DIR"
  elif [[ -f public/docker/Dockerfile.agent ]]; then
    echo ">> docker build -f public/docker/Dockerfile.agent -t $IMAGE public/"
    docker build -f public/docker/Dockerfile.agent -t "$IMAGE" public/
  else
    echo "no Dockerfile.agent (looked in $REPO_DIR/docker and public/docker)" >&2
    exit 2
  fi
fi

PORT="${ACP_PORT:-$(python3 -c 'import socket; s=socket.socket(); s.bind(("",0)); print(s.getsockname()[1]); s.close()')}"
NAME="openmono_smoke_$$"
VOLUME_NAME="openmono-sessions-smoke-$$"
# This container's own ACP token directory (per published port, outside the
# shared ~/.openmono). The agent writes a fresh token there on every start.
TOKEN_DIR="${XDG_STATE_HOME:-$HOME/.local/state}/openmono/acp/port-$PORT"
( umask 077; mkdir -p "$TOKEN_DIR" ); chmod 700 "$TOKEN_DIR"; rm -f "$TOKEN_DIR/acp.token"
AUTH_CFG="$(mktemp)"; chmod 600 "$AUTH_CFG"

cleanup() {
  docker stop "$NAME" >/dev/null 2>&1 || true
  docker volume rm "$VOLUME_NAME" >/dev/null 2>&1 || true
  rm -f "$AUTH_CFG"
  rm -f "$WORKSPACE/.openmono/agent.lock"
  rmdir "$WORKSPACE/.openmono" 2>/dev/null || true
}
trap cleanup EXIT

echo ">> docker run on port $PORT"
docker run -d --rm --name "$NAME" \
  -v "$WORKSPACE:/workspace" \
  -v "$VOLUME_NAME:/data" \
  -v "$TOKEN_DIR:/run/openmono/acp" \
  -e OPENMONO_ACP_TOKEN_DIR=/run/openmono/acp \
  -p "127.0.0.1:$PORT:7475" \
  -e HOST_ACP_PORT="$PORT" \
  -e HOST_WORKSPACE_PATH="$WORKSPACE" \
  "$IMAGE" >/dev/null

echo ">> waiting for the ACP auth token"
TOKEN=""
for _ in $(seq 1 60); do
  # Read through the container (the file may be owned by the container user).
  TOKEN="$(docker exec "$NAME" sh -c 'tr -d "[:space:]" < /run/openmono/acp/acp.token' 2>/dev/null || true)"
  if [[ -n "$TOKEN" ]]; then break; fi
  sleep 0.5
done
if [[ -z "$TOKEN" ]]; then
  echo "ACP auth token was not written" >&2
  exit 1
fi
# Header via a 0600 curl config file: the token never appears in argv.
printf 'header = "Authorization: Bearer %s"\n' "$TOKEN" > "$AUTH_CFG"
unset TOKEN
AUTH=(-K "$AUTH_CFG")

echo ">> waiting for /api/v1/discovery"
for _ in $(seq 1 60); do
  if curl -fsS "${AUTH[@]}" "http://127.0.0.1:$PORT/api/v1/discovery" >/dev/null 2>&1; then break; fi
  sleep 0.5
done

echo ">> discovery"
DISC=$(curl -fsS "${AUTH[@]}" "http://127.0.0.1:$PORT/api/v1/discovery")
echo "$DISC"
echo "$DISC" | jq -e ".host_workspace == \"$WORKSPACE\"" >/dev/null

echo ">> lock file"
test -f "$WORKSPACE/.openmono/agent.lock"
jq -e ".port == $PORT" "$WORKSPACE/.openmono/agent.lock" >/dev/null
jq -e ".host_workspace == \"$WORKSPACE\"" "$WORKSPACE/.openmono/agent.lock" >/dev/null

echo ">> POST /sessions"
SID=$(curl -fsS -X POST "http://127.0.0.1:$PORT/api/v1/sessions" \
  "${AUTH[@]}" -H 'Content-Type: application/json' -d '{}' | jq -r .session_id)
echo "session_id=$SID"
test -n "$SID"

echo ">> GET /sessions/$SID"
curl -fsS "${AUTH[@]}" "http://127.0.0.1:$PORT/api/v1/sessions/$SID" >/dev/null

echo ">> POST /sessions/$SID/turn (looking for `event: done`)"
STREAM=$(curl -N -fsS -X POST "http://127.0.0.1:$PORT/api/v1/sessions/$SID/turn" \
  "${AUTH[@]}" \
  -H 'Content-Type: application/json' \
  -H 'Accept: text/event-stream' \
  --max-time 60 \
  -d '{"message":"Reply with exactly: pong"}' | head -n 200)
echo "$STREAM" | grep -q "^event: done" || {
  echo "no `event: done` in stream:" >&2
  echo "$STREAM" >&2
  exit 1
}

echo "OK"
