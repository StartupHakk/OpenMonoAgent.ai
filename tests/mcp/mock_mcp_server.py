#!/usr/bin/env python3
"""A mock MCP server for exercising OpenMono's remote MCP client.

Stdlib only. Three modes, one per transport the client implements:

  streamable  streamable HTTP (protocol 2025-03-26): one endpoint, JSON or
              SSE response bodies, Mcp-Session-Id on initialize.
  sse         the legacy HTTP+SSE transport (protocol 2024-11-05): GET the
              endpoint, receive an "endpoint" event, POST to the URL it names,
              responses arrive back on the SSE stream.
  oauth       streamable HTTP plus a complete OAuth 2.1 authorization server:
              discovery, dynamic client registration, a 302 authorize that
              hands a code to the client's loopback listener, token exchange
              and refresh. Requests without a valid bearer token get 401.

Prints "READY <port>" on stdout once listening, so a test harness can wait.
GET /__test/state returns call counts (authorize, code exchange, refresh,
tool calls) so a test can assert which OAuth path was taken.
"""

import argparse
import base64
import hashlib
import json
import secrets
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PROTOCOL_STREAMABLE = "2025-03-26"
PROTOCOL_LEGACY = "2024-11-05"

TOOLS = [
    {
        "name": "echo",
        "description": "Echo the text back. Used to prove a tool call round-trips.",
        "inputSchema": {
            "type": "object",
            "properties": {"text": {"type": "string", "description": "Text to echo"}},
            "required": ["text"],
        },
    },
    {
        "name": "add",
        "description": "Add two numbers.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "a": {"type": "number", "description": "First addend"},
                "b": {"type": "number", "description": "Second addend"},
            },
            "required": ["a", "b"],
        },
    },
]

SCOPES = ["mcp:tools", "mcp:resources"]


class State:
    """Shared, lock-guarded counters and issued credentials."""

    def __init__(self, mode, token_lifetime):
        self.mode = mode
        self.token_lifetime = token_lifetime
        self.lock = threading.Lock()
        self.counts = {
            "authorize": 0,
            "token_code": 0,
            "token_refresh": 0,
            "register": 0,
            "tool_calls": 0,
            "requests": 0,
        }
        self.clients = {}      # client_id -> registration payload
        self.codes = {}        # code -> {"client_id", "redirect_uri", "challenge"}
        self.tokens = {}       # access_token -> {"scope", "issued_at"}
        self.refresh = {}      # refresh_token -> {"scope"}
        self.sessions = set()

    def bump(self, key):
        with self.lock:
            self.counts[key] = self.counts.get(key, 0) + 1

    def snapshot(self):
        with self.lock:
            return {
                "mode": self.mode,
                "counts": dict(self.counts),
                "live_tokens": len(self.tokens),
                "issued_clients": len(self.clients),
            }


def tool_call_result(name, arguments):
    if name == "echo":
        text = arguments.get("text", "")
        return {"content": [{"type": "text", "text": f"echo: {text}"}], "isError": False}
    if name == "add":
        try:
            total = float(arguments.get("a", 0)) + float(arguments.get("b", 0))
        except (TypeError, ValueError):
            return {"content": [{"type": "text", "text": "add: both arguments must be numbers"}], "isError": True}
        total = int(total) if total.is_integer() else total
        return {"content": [{"type": "text", "text": str(total)}], "isError": False}
    return {
        "content": [{"type": "text", "text": f"unknown tool: {name}"}],
        "isError": True,
    }


def handle_jsonrpc(state, message, session_id_issued):
    """Return (status, headers, body) for one JSON-RPC message."""
    method = message.get("method", "")
    has_id = "id" in message
    rid = message.get("id")

    if not has_id:
        # A notification: accepted, nothing to answer.
        return 202, {}, b""

    if method == "initialize":
        sid = session_id_issued or secrets.token_hex(8)
        result = {
            "protocolVersion": (
                PROTOCOL_LEGACY if state.mode == "sse" else PROTOCOL_STREAMABLE
            ),
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": {"name": f"mock-mcp-{state.mode}", "version": "0.0.1"},
            "instructions": "Mock server used to exercise the OpenMono MCP client.",
        }
        with state.lock:
            state.sessions.add(sid)
        return 200, {"Mcp-Session-Id": sid}, {"jsonrpc": "2.0", "id": rid, "result": result}

    if method == "tools/list":
        result = {"tools": TOOLS}
        return 200, {}, {"jsonrpc": "2.0", "id": rid, "result": result}

    if method == "tools/call":
        params = message.get("params") or {}
        state.bump("tool_calls")
        result = tool_call_result(params.get("name", ""), params.get("arguments") or {})
        return 200, {}, {"jsonrpc": "2.0", "id": rid, "result": result}

    if method == "resources/list":
        return 200, {}, {
            "jsonrpc": "2.0",
            "id": rid,
            "result": {"resources": []},
        }

    if method == "ping":
        return 200, {}, {"jsonrpc": "2.0", "id": rid, "result": {}}

    return 200, {}, {
        "jsonrpc": "2.0",
        "id": rid,
        "error": {"code": -32601, "message": f"method not found: {method}"},
    }


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "MockMCP/0.1"

    # --- helpers -----------------------------------------------------------

    def log_message(self, fmt, *args):
        if ARGS.verbose:
            sys.stderr.write("[mock] " + (fmt % args) + "\n")

    def _send(self, status, body=b"", content_type="application/json", extra_headers=None):
        if isinstance(body, str):
            body = body.encode()
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        for key, value in (extra_headers or {}).items():
            self.send_header(key, value)
        self.end_headers()
        if body:
            self.wfile.write(body)

    def _json(self, status, payload, extra_headers=None):
        self._send(status, json.dumps(payload), extra_headers=extra_headers)

    def _read_body(self):
        length = int(self.headers.get("Content-Length") or 0)
        return self.rfile.read(length) if length else b""

    def _origin(self):
        host = self.headers.get("Host") or f"{ARGS.host}:{self.server.server_address[1]}"
        return f"http://{host}"

    def _bearer(self):
        header = self.headers.get("Authorization") or ""
        if not header.startswith("Bearer "):
            return None
        return header[len("Bearer "):].strip() or None

    def _authorized(self):
        """True when the request carries a token this server issued."""
        token = self._bearer()
        if token is None:
            return False
        with STATE.lock:
            return token in STATE.tokens

    def _sse_headers(self):
        return {
            "Cache-Control": "no-cache",
            "Connection": "keep-alive",
            "X-Accel-Buffering": "no",
        }

    # --- GET ---------------------------------------------------------------

    def do_GET(self):
        parsed = urllib.parse.urlparse(self.path)
        path = parsed.path
        query = urllib.parse.parse_qs(parsed.query)

        if path == "/__test/state":
            return self._json(200, STATE.snapshot())

        if path == "/.well-known/oauth-authorization-server":
            return self._json(200, self._server_metadata())

        if path in (
            "/.well-known/oauth-protected-resource",
            "/.well-known/oauth-protected-resource/mcp",
        ):
            return self._json(200, self._resource_metadata())

        if path == "/authorize":
            return self._authorize(query)

        if path == "/mcp":
            if STATE.mode == "oauth" and not self._authorized():
                return self._json(
                    401, {"error": "invalid_token", "error_description": "missing or unknown bearer token"}
                )
            if STATE.mode == "sse":
                return self._legacy_sse_stream()
            # streamable: a GET with no body is a stream the client may open;
            # answer 405 so the client does not hang waiting for events.
            return self._json(405, {"error": "method not allowed; POST JSON-RPC to /mcp"})

        return self._json(404, {"error": f"no route for GET {path}"})

    def _server_metadata(self):
        origin = self._origin()
        return {
            "issuer": origin,
            "authorization_endpoint": f"{origin}/authorize",
            "token_endpoint": f"{origin}/token",
            "registration_endpoint": f"{origin}/register",
            "response_types_supported": ["code"],
            "grant_types_supported": ["authorization_code", "refresh_token"],
            "token_endpoint_auth_methods_supported": ["none"],
            "code_challenge_methods_supported": ["S256"],
            "scopes_supported": SCOPES,
        }

    def _resource_metadata(self):
        origin = self._origin()
        return {
            "resource": f"{origin}/mcp",
            "authorization_servers": [origin],
            "scopes_supported": SCOPES,
            "bearer_methods_supported": ["header"],
        }

    def _authorize(self, query):
        """Hand a code to the client's loopback listener with a 302."""
        STATE.bump("authorize")
        redirect = (query.get("redirect_uri") or [""])[0]
        state_param = (query.get("state") or [""])[0]
        challenge = (query.get("code_challenge") or [""])[0]
        client_id = (query.get("client_id") or [""])[0]

        if not redirect:
            return self._json(400, {"error": "invalid_request", "error_description": "redirect_uri required"})

        code = secrets.token_urlsafe(24)
        with STATE.lock:
            STATE.codes[code] = {
                "client_id": client_id,
                "redirect_uri": redirect,
                "challenge": challenge,
            }

        target = f"{redirect}{'&' if '?' in redirect else '?'}code={urllib.parse.quote(code)}"
        if state_param:
            target += f"&state={urllib.parse.quote(state_param)}"

        self.send_response(302)
        self.send_header("Location", target)
        self.send_header("Content-Length", "0")
        self.end_headers()

    # --- POST --------------------------------------------------------------

    def do_POST(self):
        parsed = urllib.parse.urlparse(self.path)
        path = parsed.path
        raw = self._read_body()

        if path == "/register":
            return self._register(raw)

        if path == "/token":
            return self._token(raw)

        if path == "/mcp" or (STATE.mode == "sse" and path.startswith("/messages")):
            return self._mcp_post(raw)

        return self._json(404, {"error": f"no route for POST {path}"})

    def _register(self, raw):
        try:
            payload = json.loads(raw or b"{}")
        except json.JSONDecodeError:
            return self._json(400, {"error": "invalid_request", "error_description": "body must be JSON"})

        STATE.bump("register")
        client_id = "mock-client-" + secrets.token_hex(6)
        registration = {
            "client_id": client_id,
            "client_id_issued_at": int(time.time()),
            "client_name": payload.get("client_name", "unknown"),
            "redirect_uris": payload.get("redirect_uris") or [],
            "grant_types": payload.get("grant_types") or [],
            "token_endpoint_auth_method": payload.get("token_endpoint_auth_method", "none"),
        }
        with STATE.lock:
            STATE.clients[client_id] = registration
        # Native clients get no secret back.
        return self._json(201, {"client_id": client_id, **registration})

    def _token(self, raw):
        form = {k: v[0] for k, v in urllib.parse.parse_qs(raw.decode(errors="replace")).items()}
        grant = form.get("grant_type", "")

        if grant == "authorization_code":
            return self._token_from_code(form)
        if grant == "refresh_token":
            return self._token_from_refresh(form)
        return self._json(
            400, {"error": "unsupported_grant_type", "error_description": f"grant_type {grant} not supported"}
        )

    def _issue(self, scope):
        access = "mock-access-" + secrets.token_hex(12)
        refresh = "mock-refresh-" + secrets.token_hex(12)
        with STATE.lock:
            STATE.tokens[access] = {"scope": scope, "issued_at": time.time()}
            STATE.refresh[refresh] = {"scope": scope}
            # Count every token ever issued, not the ones still live: refreshes
            # rotate the access token, so the live set is not a useful signal.
            STATE.counts["tokens_issued"] = STATE.counts.get("tokens_issued", 0) + 1
        return {
            "access_token": access,
            "token_type": "Bearer",
            "expires_in": STATE.token_lifetime,
            "refresh_token": refresh,
            "scope": scope,
        }

    def _token_from_code(self, form):
        code = form.get("code", "")
        with STATE.lock:
            record = STATE.codes.pop(code, None)
        if record is None:
            return self._json(400, {"error": "invalid_grant", "error_description": "unknown or used code"})

        verifier = form.get("code_verifier", "")
        challenge = record.get("challenge") or ""
        if challenge:
            digest = hashlib.sha256(verifier.encode()).digest()
            computed = base64.urlsafe_b64encode(digest).rstrip(b"=").decode()
            if computed != challenge:
                return self._json(400, {"error": "invalid_grant", "error_description": "PKCE verifier mismatch"})

        STATE.bump("token_code")
        return self._json(200, self._issue(form.get("scope", " ".join(SCOPES))))

    def _token_from_refresh(self, form):
        token = form.get("refresh_token", "")
        with STATE.lock:
            known = token in STATE.refresh
            if known:
                STATE.refresh.pop(token, None)
        if not known:
            return self._json(400, {"error": "invalid_grant", "error_description": "unknown refresh token"})

        STATE.bump("token_refresh")
        return self._json(200, self._issue(" ".join(SCOPES)))

    def _mcp_post(self, raw):
        STATE.bump("requests")
        if STATE.mode == "oauth" and not self._authorized():
            return self._json(
                401, {"error": "invalid_token", "error_description": "missing or unknown bearer token"}
            )

        try:
            message = json.loads(raw or b"{}")
        except json.JSONDecodeError:
            return self._json(400, {"error": "invalid_request", "error_description": "body must be JSON"})

        if STATE.mode == "sse":
            # Legacy transport: the answer travels on the SSE stream, not here.
            status, headers, body = handle_jsonrpc(STATE, message, None)
            with STATE.lock:
                STATE.pending = getattr(STATE, "pending", {})
            session = (urllib.parse.parse_qs(urllib.parse.urlparse(self.path).query).get("session") or [""])[0]
            with STATE.lock:
                queue = STATE.queues.get(session)
            if queue is not None:
                queue.append((status, headers, body))
                queue.event.set()
            return self._send(202, b"", content_type="text/plain")

        status, headers, body = handle_jsonrpc(STATE, message, None)
        if status == 202:
            return self._send(202, b"", content_type="text/plain")
        return self._json(status, body, extra_headers=headers)

    def _legacy_sse_stream(self):
        session = secrets.token_hex(6)
        origin = self._origin()
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "close")
        self.end_headers()

        endpoint = f"{origin}/messages?session={session}"
        self.wfile.write(f"event: endpoint\ndata: {endpoint}\n\n".encode())
        self.wfile.flush()

        queue = _Queue()
        with STATE.lock:
            STATE.queues = getattr(STATE, "queues", {})
            STATE.queues[session] = queue

        deadline = time.time() + SSE_IDLE_TIMEOUT
        try:
            while time.time() < deadline:
                item = queue.get(timeout=min(1.0, max(0.05, deadline - time.time())))
                if item is None:
                    continue
                status, headers, body = item
                if isinstance(body, dict):
                    body = json.dumps(body)
                elif isinstance(body, str):
                    body = body.encode()
                payload = f"event: message\ndata: {body}\n\n"
                self.wfile.write(payload.encode())
                self.wfile.flush()
        except (BrokenPipeError, ConnectionResetError):
            pass
        finally:
            with STATE.lock:
                STATE.queues.pop(session, None)
            try:
                self.close_connection = True
            except Exception:
                pass


class _Queue:
    """A tiny blocking queue used to push SSE messages from POST threads."""

    def __init__(self):
        self.items = []
        self.event = threading.Event()

    def append(self, item):
        self.items.append(item)

    def get(self, timeout=1.0):
        end = time.time() + timeout
        while True:
            if self.items:
                return self.items.pop(0)
            remaining = end - time.time()
            if remaining <= 0:
                return None
            self.event.wait(min(0.2, remaining))
            self.event.clear()


SSE_IDLE_TIMEOUT = 120.0


def main():
    global ARGS, STATE

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=["streamable", "sse", "oauth"], default="streamable")
    parser.add_argument("--port", type=int, default=0, help="0 picks a free port")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument(
        "--token-lifetime",
        type=int,
        default=3600,
        help="expires_in for issued tokens; use a negative value to force refresh",
    )
    parser.add_argument("--verbose", action="store_true")
    ARGS = parser.parse_args()

    STATE = State(ARGS.mode, ARGS.token_lifetime)

    server = ThreadingHTTPServer((ARGS.host, ARGS.port), Handler)
    server.daemon_threads = True
    port = server.server_address[1]

    print(f"READY {port}", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()