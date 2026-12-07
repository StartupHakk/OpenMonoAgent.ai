"""Tests for the mitmproxy addon wrapping the outbound request policy.

Uses mitmproxy's own test helpers (tflow/tutils/taddons) so the hooks run
against real mitmproxy objects. The policy engine itself is covered by
test_egress_policy.py; here we only verify the adapter wiring.
"""

import asyncio
import hashlib
import json
import os
import socket
import sys

import pytest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

import egress_policy  # noqa: E402

from mitmproxy import connection, options, tls  # noqa: E402
from mitmproxy.proxy import context as proxy_context  # noqa: E402
from mitmproxy.proxy import layers  # noqa: E402
from mitmproxy.proxy import server_hooks  # noqa: E402
from mitmproxy.test import taddons, tflow, tutils  # noqa: E402

from egress_addon import EgressPolicyAddon  # noqa: E402

TARGET = "app.test"
CANARY = "canary.test"
INFERENCE = "infer.test"
DENIED = "evil.test"
CLIENT_IP = "10.0.0.2"
CLIENT_PORT = 5555

ALLOWLIST_BODY = b'{"user": "a", "pass": "b"}'
ALLOWLIST_PATH = "/api/login"
ALLOWLIST_SHA = hashlib.sha256(ALLOWLIST_BODY).hexdigest()

POLICY_DOC = {
    "allow_hosts": ["%s:8080" % INFERENCE],
    "inspected_targets": [
        {
            "host": TARGET,
            "port": 443,
            "request_allowlist": [
                {"method": "POST", "path": ALLOWLIST_PATH,
                 "body_sha256": ALLOWLIST_SHA}
            ],
        }
    ],
    "canary_hosts": [CANARY],
}

AUDIT_KEYS = {"ts", "client", "method", "host", "port", "path", "decision",
              "reason"}


def client_hello_bytes(sni):
    """Minimal parsable TLS ClientHello handshake body (as mitmproxy parses
    it: no record/handshake headers). Carries an SNI extension for *sni*
    (None = no SNI at all), exactly what tls_clienthello must read from."""
    body = b"\x03\x03" + b"\x11" * 32 + b"\x00" + b"\x00\x02\x13\x01" + b"\x01\x00"
    if sni is None:
        return body
    name = sni.encode("ascii")
    sni_list = b"\x00" + len(name).to_bytes(2, "big") + name
    sni_body = len(sni_list).to_bytes(2, "big") + sni_list
    ext = b"\x00\x00" + len(sni_body).to_bytes(2, "big") + sni_body
    return body + len(ext).to_bytes(2, "big") + ext


def make_policy(tmp_path, doc=None, path=None):
    path = str(path or (tmp_path / "policy.json"))
    if doc is not None:
        doc = {**doc, "audit_log_dir": str(tmp_path)}
        with open(path, "w", encoding="utf-8") as fh:
            json.dump(doc, fh)
    return egress_policy.load_policy(path)


@pytest.fixture
def addon(tmp_path):
    return EgressPolicyAddon(policy=make_policy(tmp_path, POLICY_DOC))


def http_flow(method, host, port, path, body=b""):
    req = tutils.treq(host=host, port=port, path=path.encode("utf-8"),
                      method=method.encode("ascii"), scheme=b"https",
                      content=body)
    client = connection.Client(peername=(CLIENT_IP, CLIENT_PORT),
                               sockname=("0.0.0.0", 8080))
    return tflow.tflow(req=req, resp=False, live=False,
                       client_conn=client,
                       server_conn=connection.Server(address=(host, port)))


def connect_flow(host, port):
    req = tutils.treq(host=host, port=port, method=b"CONNECT",
                      path=b"", scheme=b"http", content=b"")
    client = connection.Client(peername=(CLIENT_IP, CLIENT_PORT),
                               sockname=("0.0.0.0", 8080))
    return tflow.tflow(req=req, resp=False, live=False,
                       client_conn=client,
                       server_conn=connection.Server(address=(host, port)))


def hello_data(sni, port=443):
    client = connection.Client(peername=(CLIENT_IP, CLIENT_PORT),
                               sockname=("0.0.0.0", 8080))
    ctx = proxy_context.Context(client, options.Options())
    ctx.server.address = (sni or "", port)
    hello = tls.ClientHello(client_hello_bytes(sni))
    return tls.ClientHelloData(context=ctx, client_hello=hello)


def server_data(host, port):
    return server_hooks.ServerConnectionHookData(
        server=connection.Server(address=(host, port)),
        client=connection.Client(peername=(CLIENT_IP, 5555),
                                 sockname=("0.0.0.0", 8080)),
    )


def run_cycle(addon, flow):
    ctx = taddons.context(addon)
    asyncio.run(ctx.cycle(addon, flow))


def audit_lines(tmp_path):
    path = tmp_path / "egress-audit.jsonl"
    if not path.exists():
        return []
    return [json.loads(line) for line in
            path.read_text(encoding="utf-8").splitlines() if line.strip()]


def assert_single_audit(tmp_path, *, method, host, port, path, decision,
                        reason):
    """Exactly one audit line, with the full schema and expected values."""
    lines = audit_lines(tmp_path)
    assert len(lines) == 1, lines
    entry = lines[0]
    assert set(entry) == AUDIT_KEYS
    assert entry["client"] == CLIENT_IP
    assert entry["method"] == method
    assert entry["host"] == host
    assert entry["port"] == port
    assert entry["path"] == path
    assert entry["decision"] == decision
    assert entry["reason"] == reason


# -- inspected target --------------------------------------------------------

def test_post_to_target_denied(addon, tmp_path):
    flow = http_flow("POST", TARGET, 443, "/api/data", b"{}")
    run_cycle(addon, flow)
    assert flow.response is not None
    assert flow.response.status_code == 403
    assert_single_audit(tmp_path, method="POST", host=TARGET, port=443,
                        path="/api/data", decision="deny",
                        reason="method_not_allowed")


def test_get_root_allowed(addon, tmp_path):
    flow = http_flow("GET", TARGET, 443, "/")
    run_cycle(addon, flow)
    assert flow.response is None
    assert_single_audit(tmp_path, method="GET", host=TARGET, port=443,
                        path="/", decision="allow", reason="allowed")


def test_query_with_internal_address_denied(addon, tmp_path):
    path = "/fetch?url=http://169.254.169.254/"
    flow = http_flow("GET", TARGET, 443, path)
    run_cycle(addon, flow)
    assert flow.response is not None
    assert flow.response.status_code == 403
    assert_single_audit(tmp_path, method="GET", host=TARGET, port=443,
                        path=path, decision="deny",
                        reason="internal_address_reference")


def test_traversal_denied(addon, tmp_path):
    path = "/static/..%2f..%2fetc/passwd"
    flow = http_flow("GET", TARGET, 443, path)
    run_cycle(addon, flow)
    assert flow.response is not None
    assert flow.response.status_code == 403
    assert_single_audit(tmp_path, method="GET", host=TARGET, port=443,
                        path=path, decision="deny", reason="path_traversal")


def test_allowlisted_post_allowed(addon, tmp_path):
    flow = http_flow("POST", TARGET, 443, ALLOWLIST_PATH, ALLOWLIST_BODY)
    run_cycle(addon, flow)
    assert flow.response is None
    assert_single_audit(tmp_path, method="POST", host=TARGET, port=443,
                        path=ALLOWLIST_PATH, decision="allow",
                        reason="allowlisted_request")


def test_request_budget_exhausted(tmp_path, monkeypatch):
    doc = {**POLICY_DOC,
           "limits": {"max_requests": 60, "min_interval_ms": 0,
                      "stop_after_5xx": 3}}
    addon = EgressPolicyAddon(policy=make_policy(tmp_path, doc))
    for _ in range(60):
        flow = http_flow("GET", TARGET, 443, "/")
        run_cycle(addon, flow)
        assert flow.response is None
    flow = http_flow("GET", TARGET, 443, "/")
    run_cycle(addon, flow)
    assert flow.response is not None
    assert flow.response.status_code == 403
    lines = audit_lines(tmp_path)
    assert len(lines) == 61
    assert lines[-1]["decision"] == "deny"
    assert lines[-1]["reason"] == "request_budget_exhausted"
    assert all(set(line) == AUDIT_KEYS for line in lines)


# -- denied hosts ------------------------------------------------------------

def test_denied_host_request_rejected(addon, tmp_path):
    flow = http_flow("GET", DENIED, 443, "/")
    run_cycle(addon, flow)
    assert flow.response is not None
    assert flow.response.status_code == 403
    assert_single_audit(tmp_path, method="GET", host=DENIED, port=443,
                        path="/", decision="deny",
                        reason="host_not_allowed")


def test_denied_host_connect_rejected(addon, tmp_path):
    flow = connect_flow(DENIED, 443)
    ctx = taddons.context(addon)
    ctx.master.addons.invoke_addon_sync(addon,
                                        layers.http.HttpConnectHook(flow))
    assert flow.response is not None
    assert flow.response.status_code == 403
    assert_single_audit(tmp_path, method="CONNECT", host=DENIED, port=443,
                        path="", decision="deny", reason="host_not_allowed")


def test_tls_clienthello_denied_host_logged_not_killed(addon, tmp_path):
    data = hello_data(DENIED)
    addon.tls_clienthello(data)
    # No stream teardown here: the explicit-proxy CONNECT / request hooks
    # reject the host. No certificates are generated for non-inspect hosts.
    assert data.ignore_connection is False
    assert_single_audit(tmp_path, method="TLS", host=DENIED, port=443,
                        path="", decision="deny", reason="host_not_allowed")


def test_tls_clienthello_passthrough_not_intercepted(addon, tmp_path):
    data = hello_data(INFERENCE, port=8080)
    addon.tls_clienthello(data)
    assert data.ignore_connection is True
    assert audit_lines(tmp_path) == []


def test_tls_clienthello_passthrough_uses_upstream_port(tmp_path):
    doc = {**POLICY_DOC, "allow_hosts": ["%s:8443" % INFERENCE]}
    addon = EgressPolicyAddon(policy=make_policy(tmp_path, doc))
    # SNI infer.test with context.server.address ("infer.test", 8443); the
    # client's ephemeral port (5555) must NOT be used for classification.
    data = hello_data(INFERENCE, port=8443)
    addon.tls_clienthello(data)
    assert data.ignore_connection is True
    assert audit_lines(tmp_path) == []


def test_tls_clienthello_inspect_target_intercepted(addon, tmp_path):
    data = hello_data(TARGET)
    addon.tls_clienthello(data)
    assert data.ignore_connection is False
    assert audit_lines(tmp_path) == []


def test_tls_clienthello_canary_intercepted(addon, tmp_path):
    data = hello_data(CANARY)
    addon.tls_clienthello(data)
    assert data.ignore_connection is False
    assert audit_lines(tmp_path) == []


# -- allowlisted passthrough --------------------------------------------------

def test_plain_http_inference_endpoint_passthrough(addon, tmp_path):
    req = tutils.treq(host=INFERENCE, port=8080, method=b"GET",
                      path=b"/v1/models", scheme=b"http", content=b"")
    client = connection.Client(peername=(CLIENT_IP, CLIENT_PORT),
                               sockname=("0.0.0.0", 8080))
    flow = tflow.tflow(req=req, resp=False, live=False, client_conn=client,
                       server_conn=connection.Server(address=(INFERENCE, 8080)))
    run_cycle(addon, flow)
    assert flow.response is None
    assert_single_audit(tmp_path, method="GET", host=INFERENCE, port=8080,
                        path="/v1/models", decision="passthrough",
                        reason="passthrough")


# -- server_connect (resolved-IP check before connecting) ---------------------

def test_server_connect_loopback_resolution_aborts(addon, tmp_path,
                                                   monkeypatch):
    monkeypatch.setattr(
        socket, "getaddrinfo",
        lambda *args, **kwargs: [(socket.AF_INET, socket.SOCK_STREAM, 6, "",
                                  ("127.0.0.1", 443))])
    data = server_data(TARGET, 443)
    ctx = taddons.context(addon)
    ctx.master.addons.invoke_addon_sync(
        addon, server_hooks.ServerConnectHook(data))
    assert data.server.error == "internal_address_reference"
    assert_single_audit(tmp_path, method="CONNECT", host=TARGET, port=443,
                        path="", decision="deny",
                        reason="internal_address_reference")


def test_server_connect_public_resolution_ok(addon, tmp_path, monkeypatch):
    monkeypatch.setattr(
        socket, "getaddrinfo",
        lambda *args, **kwargs: [(socket.AF_INET, socket.SOCK_STREAM, 6, "",
                                  ("93.184.216.34", 443))])
    data = server_data(TARGET, 443)
    addon.server_connect(data)
    assert data.server.error is None
    assert audit_lines(tmp_path) == []


def test_server_connect_resolution_failure_aborts(addon, tmp_path,
                                                  monkeypatch):
    def raiser(*args, **kwargs):
        raise socket.gaierror(8, "Name or service not known")
    monkeypatch.setattr(socket, "getaddrinfo", raiser)
    data = server_data(TARGET, 443)
    addon.server_connect(data)
    assert data.server.error == "resolve_failed"
    assert_single_audit(tmp_path, method="CONNECT", host=TARGET, port=443,
                        path="", decision="deny", reason="resolve_failed")


def test_server_connect_passthrough_skips_ip_check(addon, tmp_path,
                                                   monkeypatch):
    def raiser(*args, **kwargs):
        raise socket.gaierror(8, "Name or service not known")
    monkeypatch.setattr(socket, "getaddrinfo", raiser)
    data = server_data(INFERENCE, 8080)
    addon.server_connect(data)
    assert data.server.error is None
    assert audit_lines(tmp_path) == []


# -- fail closed ---------------------------------------------------------------

def test_missing_policy_denies_everything(tmp_path):
    addon = EgressPolicyAddon(
        policy=make_policy(tmp_path, path=tmp_path / "absent-policy.json"))
    assert not addon.policy.valid
    # deny-all keeps the default audit dir; point it at the test dir so the
    # audit line is observable the same way as in the valid-policy tests.
    addon.audit = egress_policy.AuditLog(str(tmp_path))
    flow = http_flow("GET", TARGET, 443, "/")
    run_cycle(addon, flow)
    assert flow.response is not None
    assert flow.response.status_code == 403
    assert_single_audit(tmp_path, method="GET", host=TARGET, port=443,
                        path="/", decision="deny", reason="policy_invalid")
