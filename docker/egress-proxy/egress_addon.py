"""mitmproxy addon for the agent egress policy proxy.

This addon is a thin adapter over ``egress_policy`` (the pure-stdlib policy
engine). All decisions — host classification, request content evaluation,
rate/budget limits, and audit logging — live in ``egress_policy`` so they can
be unit-tested without mitmproxy.

Deployment / CA note
--------------------
The agent trusts this proxy for TLS interception, so the proxy's certificate
authority must be provisioned by the deployment, NOT generated on first start.
Set ``OPENMONO_EGRESS_CA_DIR`` to a mitmproxy confdir that already contains
``mitmproxy-ca.pem`` (plus its cert/key files). The container entrypoint is
responsible for refusing to start when that directory or CA file is absent, so
no long-lived CA is ever created silently at runtime.

Behaviour summary
-----------------
* ``tls_clienthello``: hosts classified "passthrough" bypass TLS interception
  entirely (no content inspection); only inspected/canary hosts are intercepted
  and therefore never get certificates generated for other hosts. Denied hosts
  are logged and left to be rejected by ``http_connect`` / ``request``.
* ``http_connect``: CONNECT tunnels to denied hosts are rejected with 403.
* ``server_connect``: before mitmproxy opens the upstream connection, the
  unresolved target host is resolved and every resolved address is checked
  against the private/internal address ranges; any restricted address aborts
  the connection via ``data.server.error``.
* ``request``: full policy evaluation; denials return a short JSON 403.
* ``response``: 5xx responses are recorded for the per-target upstream error
  budget.
"""

from __future__ import annotations

import json
import socket
import sys
import time

import egress_policy

ENV_CA_DIR = "OPENMONO_EGRESS_CA_DIR"


class EgressPolicyAddon:
    def __init__(self, policy=None):
        self.policy = policy if policy is not None else egress_policy.load_policy()
        self.state = egress_policy.RequestState()
        self.audit = egress_policy.AuditLog(self.policy.audit_log_dir)
        if not self.policy.valid:
            print("egress-proxy: policy invalid, running deny-all: %s"
                  % self.policy.error, file=sys.stderr)

    # -- helpers ----------------------------------------------------------

    def _client(self, conn):
        try:
            peer = conn.peername
            return peer[0] if peer else ""
        except (AttributeError, IndexError, TypeError):
            return ""

    def _log(self, *, client, method, host, port, path, decision, reason):
        self.audit.record(client=client, method=method, host=host, port=port,
                          path=path, decision=decision, reason=reason)

    def _block(self, flow, reason):
        flow.response = self._forbidden(reason)

    @staticmethod
    def _forbidden(reason):
        from mitmproxy import http
        body = json.dumps({"blocked": True, "reason": str(reason)})
        return http.Response.make(403, body, {"Content-Type": "application/json"})

    # -- hooks ------------------------------------------------------------

    def tls_clienthello(self, data):
        hello = data.client_hello
        host = (hello.sni or "").lower()
        if not host:
            return
        srv = data.context.server.address
        port = srv[1] if srv else 443
        cls = egress_policy.classify_connection(host, port, self.policy)
        if cls.reason == "passthrough":
            # Infrastructure passthrough: no TLS interception, no inspection,
            # and no certificates are generated for this connection.
            data.ignore_connection = True
        elif cls.allowed:
            # Inspected target or canary host: intercept as usual.
            data.ignore_connection = False
        else:
            # Denied host: log the deny only. Do not intercept, do not kill the
            # stream here — the explicit-proxy CONNECT (and the plain HTTP
            # request path) is rejected with 403 by http_connect / request.
            self._log(client=self._client(data.context.client), method="TLS",
                      host=host, port=port, path="", decision="deny",
                      reason=cls.reason)
            data.ignore_connection = False

    def http_connect(self, flow):
        cls = egress_policy.classify_connection(flow.request.host,
                                                flow.request.port, self.policy)
        if not cls.allowed:
            self._log(client=self._client(flow.client_conn), method="CONNECT",
                      host=flow.request.host, port=flow.request.port, path="",
                      decision="deny", reason=cls.reason)
            self._block(flow, cls.reason)

    def server_connect(self, data):
        server = data.server
        address = server.address
        if not address:
            return
        host, port = address[0], address[1]
        cls = egress_policy.classify_connection(host, port, self.policy)
        if cls.reason == "passthrough":
            # Allowlisted passthrough host: connect without an IP check.
            return
        try:
            infos = socket.getaddrinfo(host, port, proto=socket.IPPROTO_TCP)
        except (socket.gaierror, UnicodeError, OSError):
            server.error = "resolve_failed"
            self._log(client=self._client(data.client), method="CONNECT",
                      host=host, port=port, path="", decision="deny",
                      reason="resolve_failed")
            return
        for info in infos:
            resolved = info[4][0]
            reason = egress_policy.check_resolved_ip(resolved, self.policy)
            if reason:
                server.error = reason
                self._log(client=self._client(data.client), method="CONNECT",
                          host=host, port=port, path="", decision="deny",
                          reason=reason)
                return

    def request(self, flow):
        request = flow.request
        cls = egress_policy.classify_connection(request.host, request.port,
                                                self.policy)
        if cls.reason == "passthrough":
            # Allowlisted plain-HTTP endpoint (e.g. an inference service):
            # allowed without content inspection.
            self._log(client=self._client(flow.client_conn),
                      method=request.method, host=request.host,
                      port=request.port, path=request.path,
                      decision="passthrough", reason="passthrough")
            return
        try:
            body = request.get_content()
        except Exception:
            body = b""
        decision = egress_policy.check_request(
            self.policy, self.state, request.method, request.host,
            request.port, request.path, dict(request.headers), body,
            self._now())
        if not decision.allowed:
            self._log(client=self._client(flow.client_conn),
                      method=request.method, host=request.host,
                      port=request.port, path=request.path,
                      decision="deny", reason=decision.reason)
            self._block(flow, decision.reason)
        else:
            self._log(client=self._client(flow.client_conn),
                      method=request.method, host=request.host,
                      port=request.port, path=request.path,
                      decision="allow", reason=decision.reason)

    def response(self, flow):
        if flow.response is not None:
            egress_policy.record_response(self.state, flow.request.host,
                                          flow.request.port, flow.response.status_code)

    @staticmethod
    def _now():
        return time.monotonic()


CA_DIR_ENV = ENV_CA_DIR

addons = [EgressPolicyAddon()]
