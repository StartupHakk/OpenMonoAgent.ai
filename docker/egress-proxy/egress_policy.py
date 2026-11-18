"""Generic outbound-request policy engine for the OpenMono agent egress policy proxy.

Pure standard library — no mitmproxy imports — so the policy logic is fully
unit-testable on its own. A mitmproxy addon wraps this engine at request time.

Policy file location comes from the environment variable OPENMONO_EGRESS_POLICY.
Loading FAILS CLOSED: an unset variable, a missing/unreadable file, invalid JSON,
or a schema violation all produce a deny-all policy (``policy.valid`` is False)
that permits nothing except the hosts listed in the optional environment variable
OPENMONO_EGRESS_FALLBACK_ALLOW_HOSTS (comma separated, default empty).

Policy JSON schema (all keys optional unless noted):

    {
      "allow_hosts": ["host" or "host:port", ...],
      "inspected_targets": [
        {
          "host": "app.test",                  # required
          "port": 443,                         # default 443
          "methods": ["GET", "HEAD", "OPTIONS"],
          "request_allowlist": [
            {"method": "POST",
             "path": "/api/login?x=1",         # exact path incl. query
             "body_sha256": "<hex sha256 of body>"}
          ],
          "limits": {"max_requests": 60,
                     "min_interval_ms": 200,
                     "stop_after_5xx": 3}
        }
      ],
      "canary_hosts": ["canary.test"],
      "limits": {"max_requests": 60, "min_interval_ms": 200, "stop_after_5xx": 3},
      "audit_log_dir": "/var/log/egress-proxy",
      "allow_private_destinations": ["10.20.0.0/16"]
    }
"""

from __future__ import annotations

import dataclasses
import hashlib
import ipaddress
import json
import os
import re
import sys
import threading
import time
from datetime import datetime, timezone
from urllib.parse import unquote, parse_qsl

ENV_POLICY_PATH = "OPENMONO_EGRESS_POLICY"
ENV_FALLBACK_ALLOW_HOSTS = "OPENMONO_EGRESS_FALLBACK_ALLOW_HOSTS"

DEFAULT_LIMITS = {"max_requests": 60, "min_interval_ms": 200, "stop_after_5xx": 3}
DEFAULT_METHODS = ["GET", "HEAD", "OPTIONS"]
CANARY_METHODS = ["GET", "HEAD"]
CANARY_PORT = 443
DEFAULT_AUDIT_LOG_DIR = "/var/log/egress-proxy"

_TOP_LEVEL_KEYS = {
    "allow_hosts", "inspected_targets", "canary_hosts",
    "limits", "audit_log_dir", "allow_private_destinations",
}
_LIMIT_KEYS = {"max_requests", "min_interval_ms", "stop_after_5xx"}


# --------------------------------------------------------------------------
# Data model
# --------------------------------------------------------------------------

@dataclasses.dataclass
class Decision:
    allowed: bool
    reason: str

    def __bool__(self) -> bool:
        return self.allowed


@dataclasses.dataclass(frozen=True)
class AllowlistEntry:
    method: str
    path: str
    body_sha256: str


@dataclasses.dataclass
class Target:
    host: str
    port: int
    methods: list
    allowlist: list
    limits: dict


@dataclasses.dataclass
class Policy:
    valid: bool = False
    error: str = ""
    allow_hosts: list = dataclasses.field(default_factory=list)
    targets: list = dataclasses.field(default_factory=list)
    canaries: list = dataclasses.field(default_factory=list)
    limits: dict = dataclasses.field(default_factory=lambda: dict(DEFAULT_LIMITS))
    audit_log_dir: str = DEFAULT_AUDIT_LOG_DIR
    allow_private_destinations: list = dataclasses.field(default_factory=list)
    fallback_allow_hosts: list = dataclasses.field(default_factory=list)


class RequestState:
    """Per-target request counters and response tallies (thread-safe)."""

    def __init__(self):
        self._lock = threading.Lock()
        self._targets = {}

    def _bucket(self, host, port):
        key = (host.strip().lower(), port)
        return self._targets.setdefault(
            key, {"requests": 0, "last_allowed": None, "count_5xx": 0}
        )

    def snapshot(self, host, port, now):
        """(requests, last_allowed, count_5xx) without committing anything."""
        with self._lock:
            b = self._bucket(host, port)
            return b["requests"], b["last_allowed"], b["count_5xx"]

    def commit_allowed(self, host, port, now):
        with self._lock:
            b = self._bucket(host, port)
            b["requests"] += 1
            b["last_allowed"] = now

    def record_response(self, host, port, status):
        with self._lock:
            b = self._bucket(host, port)
            if status is not None and int(status) >= 500:
                b["count_5xx"] += 1


class AuditLog:
    """One JSON line per decision. Never records bodies or header values.

    Falls back to stderr if the log directory/file cannot be written; never
    raises.
    """

    def __init__(self, directory):
        self.directory = str(directory)
        self._lock = threading.Lock()

    def record(self, *, client="", method="", host="", port=None, path="",
               decision="", reason=""):
        line = json.dumps({
            "ts": datetime.now(timezone.utc).isoformat(),
            "client": str(client or ""),
            "method": str(method or ""),
            "host": str(host or ""),
            "port": port,
            "path": str(path or ""),
            "decision": decision,
            "reason": str(reason or ""),
        }, ensure_ascii=False, sort_keys=True)
        with self._lock:
            try:
                os.makedirs(self.directory, exist_ok=True)
                with open(os.path.join(self.directory, "egress-audit.jsonl"), "a",
                          encoding="utf-8") as fh:
                    fh.write(line + "\n")
            except OSError as exc:
                print("egress-audit stderr: " + line, file=sys.stderr)
                print("egress-audit write error: %s" % exc, file=sys.stderr)


# --------------------------------------------------------------------------
# Loading (fail closed)
# --------------------------------------------------------------------------

def deny_all_policy(error):
    return Policy(valid=False, error=error,
                  fallback_allow_hosts=_fallback_hosts())


def _fallback_hosts():
    raw = os.environ.get(ENV_FALLBACK_ALLOW_HOSTS) or ""
    return [entry.strip().lower() for entry in raw.split(",") if entry.strip()]


def _limits_ok(value):
    if not isinstance(value, dict):
        return False
    for key, val in value.items():
        if key not in _LIMIT_KEYS:
            return False
        if isinstance(val, bool) or not isinstance(val, (int, float)) or val < 0:
            return False
    return True


def _allowlist_ok(entries):
    if not isinstance(entries, list):
        return False
    for entry in entries:
        if not isinstance(entry, dict):
            return False
        method = entry.get("method")
        path = entry.get("path")
        sha = entry.get("body_sha256")
        if not isinstance(method, str) or not method.strip():
            return False
        if not isinstance(path, str) or not path:
            return False
        if not isinstance(sha, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", sha):
            return False
    return True


def _parse_policy_obj(obj):
    if not isinstance(obj, dict):
        raise ValueError("policy root must be a JSON object")
    unknown = set(obj) - _TOP_LEVEL_KEYS
    if unknown:
        raise ValueError("unknown top-level keys: %s" % ", ".join(sorted(unknown)))

    def string_list(key):
        value = obj.get(key, [])
        if not isinstance(value, list) or not all(
                isinstance(item, str) and item.strip() for item in value):
            raise ValueError("%s must be a list of non-empty strings" % key)
        return [item.strip() for item in value]

    allow_hosts = string_list("allow_hosts")
    canaries = string_list("canary_hosts")

    raw_targets = obj.get("inspected_targets", [])
    if not isinstance(raw_targets, list):
        raise ValueError("inspected_targets must be a list")
    targets = []
    for item in raw_targets:
        if not isinstance(item, dict):
            raise ValueError("inspected_targets entries must be objects")
        host = item.get("host")
        if not isinstance(host, str) or not host.strip():
            raise ValueError("inspected target needs a non-empty 'host'")
        port = item.get("port", 443)
        if isinstance(port, bool) or not isinstance(port, int) or not 0 < port <= 65535:
            raise ValueError("inspected target port must be an integer 1..65535")
        methods = item.get("methods", list(DEFAULT_METHODS))
        if not isinstance(methods, list) or not all(
                isinstance(m, str) and m.strip() for m in methods):
            raise ValueError("methods must be a list of strings")
        methods = [m.strip().upper() for m in methods]
        allowlist_raw = item.get("request_allowlist", [])
        if not _allowlist_ok(allowlist_raw):
            raise ValueError("request_allowlist entries need method, path and "
                             "64-hex body_sha256")
        allowlist = [AllowlistEntry(entry["method"].strip().upper(),
                                    entry["path"],
                                    entry["body_sha256"].lower())
                     for entry in allowlist_raw]
        limits = item.get("limits", {})
        if not _limits_ok(limits):
            raise ValueError("target limits must be an object with numeric "
                             "max_requests/min_interval_ms/stop_after_5xx")
        targets.append(Target(host.strip().lower(), port, methods, allowlist,
                              limits))

    limits = obj.get("limits", dict(DEFAULT_LIMITS))
    if not _limits_ok(limits):
        raise ValueError("limits must be an object with numeric "
                         "max_requests/min_interval_ms/stop_after_5xx")

    audit_dir = obj.get("audit_log_dir", DEFAULT_AUDIT_LOG_DIR)
    if not isinstance(audit_dir, str) or not audit_dir.strip():
        raise ValueError("audit_log_dir must be a non-empty string")

    cidrs = string_list("allow_private_destinations")
    parsed_cidrs = []
    for cidr in cidrs:
        try:
            parsed_cidrs.append(ipaddress.ip_network(cidr, strict=False))
        except ValueError as exc:
            raise ValueError("bad allow_private_destinations entry %r: %s" % (cidr, exc))

    return Policy(valid=True, allow_hosts=[h.strip().lower() for h in allow_hosts],
                  targets=targets,
                  canaries=[h.strip().lower() for h in canaries],
                  limits=dict(limits),
                  audit_log_dir=audit_dir.strip(),
                  allow_private_destinations=parsed_cidrs)


def load_policy(path=None):
    """Load the policy from *path* (default: $OPENMONO_EGRESS_POLICY).

    Never raises: on any problem returns a deny-all Policy with
    ``valid=False`` and a populated ``error``.
    """
    fallback = _fallback_hosts()
    if path is None:
        path = os.environ.get(ENV_POLICY_PATH)
    if not path:
        p = deny_all_policy("policy path unset: %s is not set" % ENV_POLICY_PATH)
        p.fallback_allow_hosts = fallback
        return p
    try:
        with open(path, "r", encoding="utf-8") as fh:
            raw = fh.read()
    except OSError as exc:
        p = deny_all_policy("policy file unreadable (%s): %s" % (path, exc))
        p.fallback_allow_hosts = fallback
        return p
    try:
        obj = json.loads(raw)
    except (json.JSONDecodeError, ValueError) as exc:
        p = deny_all_policy("policy file %s is not valid JSON: %s" % (path, exc))
        p.fallback_allow_hosts = fallback
        return p
    try:
        policy = _parse_policy_obj(obj)
    except ValueError as exc:
        p = deny_all_policy("policy file %s failed schema validation: %s" % (path, exc))
        p.fallback_allow_hosts = fallback
        return p
    return policy


# --------------------------------------------------------------------------
# Host matching
# --------------------------------------------------------------------------

def _match_host_entry(entry, host):
    entry = entry.strip().lower()
    host = host.strip().lower()
    if entry.startswith("*."):
        base = entry[2:]
        if not base:
            return False
        return host.endswith("." + base) and host != base
    return host == entry


def _entry_matches(entries, host, port, require_port):
    for entry in entries:
        if ":" in entry:
            ehost, _, eport = entry.rpartition(":")
            if not eport.isdigit():
                continue
            if _match_host_entry(ehost, host) and int(eport) == port:
                return True
        elif not require_port and _match_host_entry(entry, host):
            return True
    return False


def find_target(policy, host, port):
    for target in policy.targets:
        if target.host == host.strip().lower() and target.port == port:
            return target
    return None


def _is_canary(policy, host):
    return any(_match_host_entry(entry, host) for entry in policy.canaries)


def _canary_target():
    return Target("", CANARY_PORT, list(CANARY_METHODS), [], {})


def limits_for(policy, target):
    merged = dict(DEFAULT_LIMITS)
    merged.update(policy.limits or {})
    merged.update(target.limits or {})
    return merged


# --------------------------------------------------------------------------
# Connection classification
# --------------------------------------------------------------------------

def classify_connection(host, port, policy):
    host = host.strip().lower()
    if _entry_matches(policy.allow_hosts, host, port, require_port=False) or \
            _entry_matches(policy.fallback_allow_hosts, host, port, require_port=False):
        return Decision(True, "passthrough")
    if find_target(policy, host, port) is not None:
        return Decision(True, "inspect")
    if _is_canary(policy, host):
        return Decision(True, "inspect")
    if not policy.valid:
        return Decision(False, "policy_invalid")
    return Decision(False, "host_not_allowed")


# --------------------------------------------------------------------------
# Resolved-IP check (inspected and canary destinations only)
# --------------------------------------------------------------------------

_RESTRICTED_NETS = [
    ipaddress.ip_network("0.0.0.0/8"),
    ipaddress.ip_network("10.0.0.0/8"),
    ipaddress.ip_network("100.64.0.0/10"),
    ipaddress.ip_network("127.0.0.0/8"),
    ipaddress.ip_network("169.254.0.0/16"),
    ipaddress.ip_network("172.16.0.0/12"),
    ipaddress.ip_network("192.168.0.0/16"),
    ipaddress.ip_network("::1/128"),
    ipaddress.ip_network("fe80::/10"),
    ipaddress.ip_network("fc00::/7"),
]


def _ip_is_restricted(addr):
    mapped = getattr(addr, "ipv4_mapped", None)
    candidates = (addr,) + ((mapped,) if mapped is not None else ())
    for a in candidates:
        if (a.is_loopback or a.is_link_local or a.is_private or a.is_reserved
                or a.is_multicast or a.is_unspecified):
            return True
        for net in _RESTRICTED_NETS:
            if a.version == net.version and a in net:
                return True
    return False


def check_resolved_ip(ip, policy):
    try:
        addr = ipaddress.ip_address(str(ip).strip())
    except ValueError:
        return "unparseable_ip"
    for net in policy.allow_private_destinations:
        if addr.version == net.version and addr in net:
            return None
    if _ip_is_restricted(addr):
        return "internal_address_reference"
    return None


# --------------------------------------------------------------------------
# Request content checks
# --------------------------------------------------------------------------

_RE_TRAVERSAL_SEQ = re.compile(r"\.\.[/\\]")
_RE_SEG_SPLIT = re.compile(r"[/\\?&=]")


def _has_traversal(value):
    if _RE_TRAVERSAL_SEQ.search(value):
        return True
    for segment in _RE_SEG_SPLIT.split(value):
        if segment == "..":
            return True
    return False
_RE_SCHEME = re.compile(
    r"(?<![\w./+-])(?:file|gopher|dict|ftp|ldap|jar|netdoc)\s*:", re.IGNORECASE)
_RE_IPV4 = re.compile(r"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])")
_RE_IPV6_LL = re.compile(r"(?<![\w:])[Ff][Ee]8[\dA-Fa-f]:")
_RE_IPV6_UL = re.compile(r"(?<![\w:])[Ff][Dd][\da-fA-F]{2}:|(?<![\w:])[Ff][Cc]0[\dA-Fa-f]:")
_RE_LOCALHOST = re.compile(r"(?<![\w.-])localhost(?![\w.-])", re.IGNORECASE)
_RE_METADATA_G = re.compile(r"metadata\.google\.internal", re.IGNORECASE)
_RE_METADATA_BARE = re.compile(r"//metadata(?![\w.-])", re.IGNORECASE)
_RE_EMBEDDED_URL = re.compile(r"(?<![\w.+-])[a-zA-Z][a-zA-Z0-9+.-]*://[^\s\"'<>\\`{}|^]*")
_RE_PROTO_RELATIVE = re.compile(r"(?<!:)//[^\s\"'<>\\`{}|^/?#]*")
_RE_INT_HOST = re.compile(r"(?<![\w.+-])(?:0[xX][0-9a-fA-F]+|\d{5,})(?=[&/?#:]|$)")
_RE_DOTTED_INT = re.compile(
    r"(?<![\w.+-])"
    r"(?:0[xX][0-9a-fA-F]+|0[0-7]+|\d{1,8})"
    r"(?:\.(?:0[xX][0-9a-fA-F]+|0[0-7]+|\d{1,8})){1,3}"
    r"(?![\w.+-])"
)


def _int_part(text):
    if text[:2].lower() == "0x":
        return int(text, 16)
    if len(text) > 1 and text[0] == "0":
        return int(text, 8)
    return int(text, 10)


def _entry_host_allowed(entry, allowed_set):
    entry = entry.strip().lower()
    if entry.startswith("[") and entry.endswith("]"):
        entry = entry[1:-1]
    if entry.endswith("."):
        entry = entry[:-1]
    if not entry:
        return False
    if entry in allowed_set:
        return True
    try:
        return bool(ipaddress.ip_address(entry))
    except ValueError:
        return False


def _inspect_value(value, allowed_set):
    """Return a deny reason for one candidate string, or None."""
    if _RE_SCHEME.search(value):
        return "disallowed_scheme"
    if _has_traversal(value):
        return "path_traversal"
    for match in _RE_IPV4.finditer(value):
        try:
            addr = ipaddress.ip_address(match.group(0))
        except ValueError:
            continue
        if _ip_is_restricted(addr):
            return "internal_address_reference"
    if _RE_IPV6_LL.search(value) or _RE_IPV6_UL.search(value):
        return "internal_address_reference"
    if "::1" in value:
        return "internal_address_reference"
    if _RE_LOCALHOST.search(value) or _RE_METADATA_G.search(value) \
            or _RE_METADATA_BARE.search(value):
        return "internal_address_reference"
    for match in _RE_INT_HOST.finditer(value):
        try:
            addr = ipaddress.ip_address(_int_part(match.group(0)))
        except ValueError:
            continue
        if _ip_is_restricted(addr):
            return "internal_address_reference"
    for match in _RE_DOTTED_INT.finditer(value):
        parts = match.group(0).split(".")
        if len(parts) != 4:
            continue
        try:
            octets = [_int_part(p) for p in parts]
        except ValueError:
            continue
        if any(o > 255 for o in octets):
            continue
        try:
            addr = ipaddress.ip_address(bytes(octets))
        except ValueError:
            continue
        if _ip_is_restricted(addr):
            return "internal_address_reference"
    for match in _RE_EMBEDDED_URL.finditer(value):
        try:
            rest = match.group(0).split("://", 1)[1]
        except ValueError:
            continue
        hostport = rest.split("/", 1)[0]
        hostpart = hostport.rpartition(":")[0] if ":" in hostport else hostport
        if hostpart and not _entry_host_allowed(hostpart, allowed_set):
            return "embedded_url_host_not_allowed"
    for match in _RE_PROTO_RELATIVE.finditer(value):
        hostpart = match.group(0)[2:]
        if hostpart and ":" in hostpart:
            hostpart = hostpart.rpartition(":")[0]
        if hostpart and not _entry_host_allowed(hostpart, allowed_set):
            return "embedded_url_host_not_allowed"
    return None


def _variants(s):
    seen = set()
    order = []

    def add(text):
        if text not in seen:
            seen.add(text)
            order.append(text)

    add(s)
    cur = s
    for _ in range(2):
        cur = unquote(cur)
        add(cur)
        if "+" in cur:
            add(cur.replace("+", " "))
    return order


def _iter_candidates(value, is_body):
    for s in _variants(value):
        yield s
        if is_body and s[:1] in "{[":
            try:
                obj = json.loads(s)
            except ValueError:
                obj = None
            if obj is not None:
                stack = [obj]
                while stack:
                    item = stack.pop()
                    if isinstance(item, dict):
                        for k, v in item.items():
                            if isinstance(k, str):
                                for cand in _variants(k):
                                    yield cand
                            if isinstance(v, (dict, list)):
                                stack.append(v)
                            elif isinstance(v, str):
                                for cand in _variants(v):
                                    yield cand
                    elif isinstance(item, list):
                        for v in item:
                            if isinstance(v, (dict, list)):
                                stack.append(v)
                            elif isinstance(v, str):
                                for cand in _variants(v):
                                    yield cand
        if is_body and "=" in s and "&" in s:
            try:
                pairs = parse_qsl(s, keep_blank_values=True, strict_parsing=False)
            except ValueError:
                pairs = []
            for k, v in pairs:
                for text in (k, v):
                    for cand in _variants(text):
                        yield cand


def _content_deny_reason(policy, target, request_host, method, path_with_query,
                         headers, body):
    allowed_set = set()
    for entry in policy.canaries:
        if ":" not in entry and not entry.startswith("*."):
            allowed_set.add(entry)
    for t in policy.targets:
        if t.host != target.host and ":" not in t.host and not t.host.startswith("*."):
            allowed_set.add(t.host)
    allowed_set.add(request_host)
    if target.host:
        allowed_set.add(target.host)

    candidates = []
    candidates.extend(_iter_candidates(path_with_query, False))
    try:
        query = path_with_query.partition("?")[2]
    except AttributeError:
        query = ""
    if query:
        for pair in query.split("&"):
            for text in (pair, pair.partition("=")[2]):
                candidates.extend(_iter_candidates(text, False))
    for value in (headers or {}).values():
        if isinstance(value, (list, tuple)):
            for item in value:
                candidates.extend(_iter_candidates(str(item), True))
        else:
            candidates.extend(_iter_candidates(str(value), True))
    if body:
        candidates.extend(_iter_candidates(
            body.decode("utf-8", "replace") if isinstance(body, (bytes, bytearray))
            else str(body), True))

    for cand in candidates:
        reason = _inspect_value(cand, allowed_set)
        if reason:
            return reason
    return None


# --------------------------------------------------------------------------
# Request decision
# --------------------------------------------------------------------------

def _effective_path(path_with_query):
    if path_with_query.startswith("*") or not path_with_query.startswith("/"):
        return "/" + path_with_query
    return path_with_query


def check_request(policy, state, method, host, port, path_with_query,
                  headers, body, now_monotonic):
    host_l = host.strip().lower()
    method = method.strip().upper()
    if path_with_query is None:
        path_with_query = ""
    headers = headers or {}
    body = body or b""
    if isinstance(body, str):
        body = body.encode("utf-8", "replace")

    cls = classify_connection(host, port, policy)
    if not cls.allowed:
        return Decision(False, cls.reason)
    if cls.reason == "passthrough":
        return Decision(True, "passthrough")

    target = find_target(policy, host_l, port)
    if target is None:
        if not _is_canary(policy, host_l):
            return Decision(False, "destination_not_allowed")
        target = _canary_target()

    effective_path = _effective_path(path_with_query)

    allowlisted = False
    for entry in target.allowlist:
        if entry.method == method and entry.path == effective_path and \
                entry.body_sha256 == hashlib.sha256(body).hexdigest():
            allowlisted = True
            break
    if not allowlisted and method not in target.methods:
        return Decision(False, "method_not_allowed")

    content_reason = _content_deny_reason(policy, target, host_l, method,
                                          path_with_query, headers, body)
    if content_reason:
        return Decision(False, content_reason)

    limits = limits_for(policy, target)
    requests, last_allowed, count_5xx = state.snapshot(host_l, port, now_monotonic)
    if requests >= int(limits["max_requests"]):
        return Decision(False, "request_budget_exhausted")
    if last_allowed is not None:
        elapsed_ms = (now_monotonic - last_allowed) * 1000.0
        if elapsed_ms < float(limits["min_interval_ms"]):
            return Decision(False, "rate_limited")
    if count_5xx >= int(limits["stop_after_5xx"]):
        return Decision(False, "upstream_5xx_limit")

    state.commit_allowed(host_l, port, now_monotonic)
    return Decision(True, "allowlisted_request" if allowlisted else "allowed")


def record_response(state, host, port, status):
    state.record_response(host, port, status)
