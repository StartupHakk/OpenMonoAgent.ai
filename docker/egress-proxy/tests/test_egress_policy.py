"""Unit tests for the agent egress policy engine (egress_policy).

No network access and no mitmproxy involved — the engine is pure stdlib.
"""

import hashlib
import json
import os
import sys

import pytest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

import egress_policy  # noqa: E402

TARGET = "app.test"
CANARY = "canary.test"
ALLOWLIST_BODY = b'{"user": "a", "pass": "b"}'
ALLOWLIST_PATH = "/api/login"
ALLOWLIST_SHA = hashlib.sha256(ALLOWLIST_BODY).hexdigest()

POLICY_DOC = {
    "allow_hosts": ["mirror.test"],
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


@pytest.fixture
def policy(tmp_path):
    path = tmp_path / "policy.json"
    path.write_text(json.dumps(POLICY_DOC), encoding="utf-8")
    loaded = egress_policy.load_policy(str(path))
    assert loaded.valid, loaded.error
    return loaded


@pytest.fixture
def state():
    return egress_policy.RequestState()


def decide(policy, state, path, method="GET", body=b"", headers=None,
           now=1000.0, host=TARGET, port=443):
    return egress_policy.check_request(policy, state, method, host, port, path,
                                       headers or {}, body, now)


def logged_decide(policy, state, audit, path, method="GET", body=b"",
                  headers=None, now=1000.0, host=TARGET, port=443):
    decision = decide(policy, state, path, method, body, headers, now, host, port)
    audit.record(client="10.1.2.3", method=method, host=host, port=port,
                 path=path, decision="allow" if decision.allowed else "deny",
                 reason=decision.reason)
    return decision


# -- basic method policy ----------------------------------------------------

def test_post_denied_method_not_allowed(policy, state):
    d = decide(policy, state, "/api/data", method="POST", body=b"x")
    assert not d.allowed
    assert d.reason == "method_not_allowed"


def test_get_root_allowed(policy, state):
    d = decide(policy, state, "/")
    assert d.allowed
    assert d.reason == "allowed"


# -- internal address references in content ---------------------------------

def test_link_local_literal_denied(policy, state):
    d = decide(policy, state, "/fetch?url=http://169.254.169.254/")
    assert not d.allowed
    assert d.reason == "internal_address_reference"


@pytest.mark.parametrize("path", [
    "/fetch?url=http%3A%2F%2F169.254.169.254%2F",
    "/fetch?url=http%253A%252F%252F169.254.169.254%252F",
    "/fetch?url=http%3A%2F%2F%31%36%39.254.169.254%2F",
])
def test_encoded_link_local_denied(policy, state, path):
    d = decide(policy, state, path)
    assert not d.allowed
    assert d.reason == "internal_address_reference"


def test_loopback_in_nested_json_body_denied(policy, state):
    body = json.dumps({"outer": {"inner": ["http://127.0.0.1:8080/"]}}).encode()
    d = decide(policy, state, "/fetch", body=body)
    assert not d.allowed
    assert d.reason == "internal_address_reference"


@pytest.mark.parametrize("path", [
    "/fetch?url=http://0xA9FEA9FE/",
    "/fetch?url=http://2852039166/",
    "/fetch?url=http://0251.0376.0251.0376/",
])
def test_integer_form_ipv4_denied(policy, state, path):
    d = decide(policy, state, path)
    assert not d.allowed
    assert d.reason == "internal_address_reference"


def test_localhost_and_metadata_reference_denied(policy, state):
    for path in ("/fetch?url=http://localhost:6379/",
                 "/fetch?url=http://metadata.google.internal/",
                 "/fetch?u=//metadata/"):
        d = decide(policy, state, path)
        assert not d.allowed, path
        assert d.reason == "internal_address_reference"


def test_ipv6_loopback_reference_denied(policy, state):
    for path in ("/fetch?url=http://[::1]/", "/fetch?url=http://[fe80::1]/"):
        d = decide(policy, state, path)
        assert not d.allowed, path
        assert d.reason == "internal_address_reference"


# -- embedded URL host rules -------------------------------------------------

def test_canary_embedded_url_allowed(policy, state):
    d = decide(policy, state, "/fetch?url=https://canary.test/x")
    assert d.allowed
    assert d.reason == "allowed"


def test_unrelated_embedded_url_denied(policy, state):
    d = decide(policy, state, "/fetch?url=https://other.test/")
    assert not d.allowed
    assert d.reason == "embedded_url_host_not_allowed"


def test_disallowed_scheme_denied(policy, state):
    for path in ("/fetch?u=file:///etc/passwd", "/fetch?u=gopher://x/y",
                 "/fetch?u=dict://h:1", "/fetch?u=ftp://h/", "/fetch?u=ldap://h/",
                 "/fetch?u=jar:http://x!/", "/fetch?u=netdoc://x",
                 "/fetch?q=%66ile%3A%2F%2Fetc%2Fpasswd"):
        d = decide(policy, state, path)
        assert not d.allowed, path
        assert d.reason == "disallowed_scheme"


# -- unknown destination -----------------------------------------------------

def test_unknown_host_classified_deny(policy):
    cls = egress_policy.classify_connection("evil.test", 443, policy)
    assert not cls.allowed
    assert cls.reason == "host_not_allowed"


def test_unknown_host_request_denied(policy, state):
    d = decide(policy, state, "/", host="evil.test")
    assert not d.allowed
    assert d.reason in ("host_not_allowed", "destination_not_allowed")


def test_allow_host_classifies_passthrough(policy):
    cls = egress_policy.classify_connection("mirror.test", 443, policy)
    assert cls.allowed
    assert cls.reason == "passthrough"


# -- exact request allowlist --------------------------------------------------

def test_allowlisted_post_allowed(policy, state):
    d = decide(policy, state, ALLOWLIST_PATH, method="POST", body=ALLOWLIST_BODY)
    assert d.allowed
    assert d.reason == "allowlisted_request"


def test_allowlisted_post_wrong_body_denied(policy, state):
    d = decide(policy, state, ALLOWLIST_PATH, method="POST",
               body=b'{"user": "z", "pass": "y"}')
    assert not d.allowed
    assert d.reason == "method_not_allowed"


def test_allowlisted_post_wrong_path_denied(policy, state):
    d = decide(policy, state, ALLOWLIST_PATH + "?x=1", method="POST",
               body=ALLOWLIST_BODY)
    assert not d.allowed
    assert d.reason == "method_not_allowed"


# -- limits -------------------------------------------------------------------

def test_request_budget(policy, state):
    now = 1000.0
    for i in range(60):
        d = decide(policy, state, "/", now=now)
        assert d.allowed, (i, d.reason)
        now += 1.0
    d = decide(policy, state, "/", now=now)
    assert not d.allowed
    assert d.reason == "request_budget_exhausted"


def test_rate_limit(policy, state):
    d1 = decide(policy, state, "/", now=1000.0)
    assert d1.allowed
    d2 = decide(policy, state, "/", now=1000.05)
    assert not d2.allowed
    assert d2.reason == "rate_limited"


def test_upstream_5xx_limit(policy, state):
    for i in range(3):
        egress_policy.record_response(state, TARGET, 443, 500 + i)
    d = decide(policy, state, "/", now=1000.0)
    assert not d.allowed
    assert d.reason == "upstream_5xx_limit"


def test_2xx_responses_do_not_count(policy, state):
    for i in range(3):
        egress_policy.record_response(state, TARGET, 443, 200 + i)
    d = decide(policy, state, "/", now=1000.0)
    assert d.allowed


# -- path traversal ------------------------------------------------------------

@pytest.mark.parametrize("path", [
    "/static/../../etc/passwd",
    "/static/%2e%2e%2f%2e%2e%2fetc/passwd",
    "/static/..%2f..%2fetc/passwd",
    "/static/%252e%252e%252fetc/passwd",
    "/a/../b",
])
def test_path_traversal_denied(policy, state, path):
    d = decide(policy, state, path)
    assert not d.allowed
    assert d.reason == "path_traversal"


# -- resolved IP ---------------------------------------------------------------

def test_resolved_ip_denies_internal(policy):
    assert egress_policy.check_resolved_ip("10.0.0.5", policy) \
        == "internal_address_reference"
    assert egress_policy.check_resolved_ip("169.254.169.254", policy) \
        == "internal_address_reference"
    assert egress_policy.check_resolved_ip("127.0.0.1", policy) \
        == "internal_address_reference"
    assert egress_policy.check_resolved_ip("100.64.0.1", policy) \
        == "internal_address_reference"
    assert egress_policy.check_resolved_ip("::1", policy) \
        == "internal_address_reference"
    assert egress_policy.check_resolved_ip("fe80::1", policy) \
        == "internal_address_reference"


def test_resolved_ip_allows_public(policy):
    assert egress_policy.check_resolved_ip("93.184.216.34", policy) is None


def test_resolved_ip_allow_private_exception(tmp_path):
    doc = dict(POLICY_DOC)
    doc["allow_private_destinations"] = ["10.20.0.0/16"]
    path = tmp_path / "p.json"
    path.write_text(json.dumps(doc), encoding="utf-8")
    pol = egress_policy.load_policy(str(path))
    assert pol.valid
    assert egress_policy.check_resolved_ip("10.20.1.2", pol) is None
    assert egress_policy.check_resolved_ip("10.0.0.5", pol) \
        == "internal_address_reference"


# -- audit log ------------------------------------------------------------------

def test_audit_log_lines_have_all_keys(policy, tmp_path):
    audit = egress_policy.AuditLog(str(tmp_path / "audit"))
    state = egress_policy.RequestState()
    decisions = [
        logged_decide(policy, state, audit, "/"),
        logged_decide(policy, state, audit, "/fetch?url=http://169.254.169.254/"),
        logged_decide(policy, state, audit, "/api/data", method="POST", body=b"x"),
    ]
    assert [d.allowed for d in decisions] == [True, False, False]
    log_file = tmp_path / "audit" / "egress-audit.jsonl"
    lines = log_file.read_text(encoding="utf-8").splitlines()
    assert len(lines) == len(decisions)
    required = {"ts", "client", "method", "host", "port", "path", "decision",
                "reason"}
    for line in lines:
        entry = json.loads(line)
        assert required <= set(entry)
        assert entry["decision"] in ("allow", "deny", "passthrough")
        assert "T" in entry["ts"]


def test_audit_log_never_contains_body_or_headers(policy, tmp_path):
    secret = "top-secret-marker"
    audit = egress_policy.AuditLog(str(tmp_path / "audit"))
    state = egress_policy.RequestState()
    logged_decide(policy, state, audit, "/", body=secret.encode(),
                  headers={"X-Marker": secret})
    text = (tmp_path / "audit" / "egress-audit.jsonl").read_text(encoding="utf-8")
    assert secret not in text


# -- fail-closed loading ---------------------------------------------------------

def test_missing_policy_file_fails_closed(tmp_path, monkeypatch):
    monkeypatch.delenv(egress_policy.ENV_FALLBACK_ALLOW_HOSTS, raising=False)
    pol = egress_policy.load_policy(str(tmp_path / "nope.json"))
    assert not pol.valid
    assert pol.error
    cls = egress_policy.classify_connection(TARGET, 443, pol)
    assert not cls.allowed
    state = egress_policy.RequestState()
    d = decide(pol, state, "/")
    assert not d.allowed
    assert egress_policy.check_resolved_ip("93.184.216.34", pol) is None


def test_unset_env_fails_closed(monkeypatch):
    monkeypatch.delenv(egress_policy.ENV_POLICY_PATH, raising=False)
    monkeypatch.delenv(egress_policy.ENV_FALLBACK_ALLOW_HOSTS, raising=False)
    pol = egress_policy.load_policy()
    assert not pol.valid
    assert not egress_policy.classify_connection(TARGET, 443, pol).allowed
    state = egress_policy.RequestState()
    assert not decide(pol, state, "/").allowed
    assert not decide(pol, state, "/", host="mirror.test").allowed


def test_invalid_json_fails_closed(tmp_path, monkeypatch):
    monkeypatch.delenv(egress_policy.ENV_FALLBACK_ALLOW_HOSTS, raising=False)
    path = tmp_path / "bad.json"
    path.write_text("{ not json", encoding="utf-8")
    pol = egress_policy.load_policy(str(path))
    assert not pol.valid
    assert not egress_policy.classify_connection(TARGET, 443, pol).allowed
    state = egress_policy.RequestState()
    assert not decide(pol, state, "/").allowed


def test_schema_violation_fails_closed(tmp_path, monkeypatch):
    monkeypatch.delenv(egress_policy.ENV_FALLBACK_ALLOW_HOSTS, raising=False)
    path = tmp_path / "s.json"
    path.write_text(json.dumps({"inspected_targets": [{"nohost": 1}]}),
                    encoding="utf-8")
    pol = egress_policy.load_policy(str(path))
    assert not pol.valid


@pytest.mark.parametrize("bad_body", [
    '{"a": 1}',
    '{"a": "1", "method": 5}',
    '{"a": "1", "unknown": 1}',
])
def test_allowlist_schema_violations(tmp_path, monkeypatch, bad_body):
    monkeypatch.delenv(egress_policy.ENV_FALLBACK_ALLOW_HOSTS, raising=False)
    doc = {
        "inspected_targets": [
            {"host": TARGET, "request_allowlist": [{"method": "POST",
                                                    "path": "/x",
                                                    "body_sha256": bad_body}]}
        ]
    }
    path = tmp_path / "s.json"
    path.write_text(json.dumps(doc), encoding="utf-8")
    pol = egress_policy.load_policy(str(path))
    assert not pol.valid


def test_fallback_allow_hosts_passthrough_when_policy_invalid(tmp_path, monkeypatch):
    monkeypatch.setenv(egress_policy.ENV_FALLBACK_ALLOW_HOSTS,
                       "infra.test, sidecar.test:5000")
    pol = egress_policy.load_policy(str(tmp_path / "nope.json"))
    assert not pol.valid
    cls = egress_policy.classify_connection("infra.test", 443, pol)
    assert cls.allowed and cls.reason == "passthrough"
    cls = egress_policy.classify_connection("sidecar.test", 5000, pol)
    assert cls.allowed and cls.reason == "passthrough"
    assert not egress_policy.classify_connection("sidecar.test", 443, pol).allowed
    assert not egress_policy.classify_connection("app.test", 443, pol).allowed
    state = egress_policy.RequestState()
    assert not decide(pol, state, "/").allowed


# -- canary direct access ---------------------------------------------------------

def test_canary_direct_get_allowed(policy, state):
    d = decide(policy, state, "/probe", host=CANARY)
    assert d.allowed


def test_canary_direct_post_denied(policy, state):
    d = decide(policy, state, "/probe", method="POST", body=b"z", host=CANARY)
    assert not d.allowed
    assert d.reason == "method_not_allowed"


def test_wildcard_subdomains_canary(policy):
    doc = dict(POLICY_DOC)
    doc["allow_hosts"] = ["*.mirror.test"]
    import tempfile
    with tempfile.TemporaryDirectory() as td:
        path = os.path.join(td, "p.json")
        with open(path, "w", encoding="utf-8") as fh:
            json.dump(doc, fh)
        pol = egress_policy.load_policy(path)
    assert egress_policy.classify_connection("a.mirror.test", 443, pol).reason \
        == "passthrough"
    cls = egress_policy.classify_connection("mirror.test", 443, pol)
    assert not cls.allowed or cls.reason != "passthrough"
    assert not egress_policy.classify_connection("xmirror.test", 443, pol).allowed
