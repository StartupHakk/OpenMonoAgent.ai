# Agent Egress Policy Proxy

A generic **outbound request policy** proxy for an agent container. It is an
explicit (forward) HTTP/HTTPS proxy built on mitmproxy that **restricts and
audits every outbound request** an agent makes: which hosts it may reach, which
methods and exact request shapes it may send, how often, and which resolved
destination addresses are acceptable. Everything is logged to a JSONL audit
file. The proxy **fails closed** — with no policy file, or an invalid one, it
permits nothing (except hosts you explicitly list as fallback allow hosts).

```
agent (HTTP_PROXY/HTTPS_PROXY=http://egress-proxy:8080)
   │  plain HTTP + CONNECT + TLS (agent trusts the proxy CA)
   ▼
egress-proxy ── policy engine (egress_policy.py) ── audit log (JSONL)
   │  only allowlisted / inspected destinations, resolved IPs checked
   ▼
target app / canary host / allowlisted plain-HTTP inference endpoint
```

Two parts:

* `egress_policy.py` — pure standard-library policy engine: classification,
  request evaluation, rate/budget limits, resolved-IP checks, audit logging.
  Fully unit-tested without mitmproxy.
* `egress_addon.py` — thin mitmproxy 11 adapter that calls the engine at
  `tls_clienthello`, `http_connect`, `server_connect`, `request`, and
  `response`.

---

## Environment variables

| Variable | Meaning |
| --- | --- |
| `OPENMONO_EGRESS_POLICY` | Path to the policy JSON file. If unset, missing, unreadable, invalid JSON, or schema-violating → **deny-all** (`policy_invalid`). |
| `OPENMONO_EGRESS_CA_DIR` | **Required at startup.** A mitmproxy confdir that already contains `mitmproxy-ca.pem`. The entrypoint refuses to start without it; the proxy never auto-generates a CA. |
| `OPENMONO_EGRESS_FALLBACK_ALLOW_HOSTS` | Optional comma-separated `host[:port]` list that stays allowed even when the policy failed to load. Default empty. |
| `OPENMONO_EGRESS_LISTEN_PORT` | Listen port (default `8080`). |

## Policy JSON schema

All keys optional unless noted. Unknown keys are rejected (fail closed).

```json
{
  "allow_hosts": ["host", "host:port"],
  "inspected_targets": [
    {
      "host": "app.test",
      "port": 443,
      "methods": ["GET", "HEAD", "OPTIONS"],
      "request_allowlist": [
        {
          "method": "POST",
          "path": "/api/login?x=1",
          "body_sha256": "<hex sha256 of the exact request body>"
        }
      ],
      "limits": { "max_requests": 60, "min_interval_ms": 200, "stop_after_5xx": 3 }
    }
  ],
  "canary_hosts": ["canary.test"],
  "limits": { "max_requests": 60, "min_interval_ms": 200, "stop_after_5xx": 3 },
  "audit_log_dir": "/var/log/egress-proxy",
  "allow_private_destinations": ["10.20.0.0/16"]
}
```

Field semantics:

* `allow_hosts` — passthrough hosts. Traffic to them is neither intercepted
  (TLS) nor content-inspected (HTTP); it is allowed and audit-logged with
  decision `passthrough`. Use for infrastructure like a plain-HTTP inference
  endpoint.
* `inspected_targets[].host` (**required per target**), `port` (default 443) —
  destinations whose TLS is intercepted and whose requests are evaluated.
* `inspected_targets[].methods` — methods allowed without an exact-match
  allowlist entry (default `["GET","HEAD","OPTIONS"]`).
* `request_allowlist[]` — exact `{method, path (incl. query), body_sha256}`
  triples. A matching POST (or any other method) is allowed regardless of
  `methods`.
* `canary_hosts` — always allowed on port 443 with `GET`/`HEAD` only. A request
  that reaches a canary host was not covered by the policy's intended flow:
  useful as a tripwire for requests your policy did not anticipate.
* `limits` — per-target (and per default) `max_requests`, `min_interval_ms`,
  `stop_after_5xx` (open the circuit after N upstream 5xx responses). Defaults
  `{"max_requests": 60, "min_interval_ms": 200, "stop_after_5xx": 3}`.
* `audit_log_dir` — where `egress-audit.jsonl` is written
  (default `/var/log/egress-proxy`).
* `allow_private_destinations` — CIDRs exempt from the private/link-local/
  reserved address check (e.g. an internal target you *do* want reachable).

### Full example

```json
{
  "allow_hosts": ["infer.test:8080"],
  "inspected_targets": [
    {
      "host": "app.test",
      "port": 443,
      "methods": ["GET", "HEAD"],
      "request_allowlist": [
        {
          "method": "POST",
          "path": "/api/login",
          "body_sha256": "2c26b46b68ffc68ff99b453c1d30413413422d706483bfa0f98a5e886266e7ae"
        }
      ],
      "limits": { "max_requests": 60, "min_interval_ms": 200, "stop_after_5xx": 3 }
    }
  ],
  "canary_hosts": ["canary.test"],
  "audit_log_dir": "/var/log/egress-proxy"
}
```

## Deny reasons

A deny appears as an HTTP 403 JSON body `{"blocked": true, "reason": "..."}`
(and is audit-logged with decision `deny`), or as an aborted upstream
connection / rejected CONNECT at the TCP layer.

Reason strings produced by the policy engine:

| Reason | Meaning |
| --- | --- |
| `policy_invalid` | No policy / invalid policy → deny-all. |
| `host_not_allowed` | Host is not an inspected target, canary, or allow host. |
| `destination_not_allowed` | Host matches no target and is not a canary (e.g. wrong port). |
| `method_not_allowed` | Method not in the target's `methods` and no exact allowlist entry matched. |
| `path_traversal` | Path or path/query contains `..` traversal segments. |
| `disallowed_scheme` | A URL parameter uses a scheme other than http/https. |
| `embedded_url_host_not_allowed` | A URL embedded in the query or body points at a host outside the policy. |
| `internal_address_reference` | A query/body value references a loopback, private, link-local, reserved, multicast, or otherwise internal address (including decimal/octal/hex encodings). |
| `unparseable_ip` | A resolved address could not be parsed as an IP. |
| `request_budget_exhausted` | Target's `max_requests` reached. |
| `rate_limited` | Requests to a target faster than `min_interval_ms`. |
| `upstream_5xx_limit` | Target accumulated `stop_after_5xx` upstream 5xx responses. |
| `resolve_failed` | (addon-level) upstream host name could not be resolved. |

Allow-side reasons (decision `allow` or `passthrough`): `allowed`,
`allowlisted_request`, `passthrough`, `inspect`.

## Audit log format

One JSON object per line at `<audit_log_dir>/egress-audit.jsonl`, with exactly
these keys:

```json
{"ts": "2026-11-16T20:30:00.123456+00:00", "client": "10.0.0.2", "method": "POST", "host": "app.test", "port": 443, "path": "/api/login", "decision": "allow", "reason": "allowlisted_request"}
```

* `ts` — UTC ISO-8601. `client` — connecting peer address. `method` / `host` /
  `port` / `path` — request shape (`path` includes the query string; `CONNECT`
  and TLS records use the connection host/port and an empty path).
* `decision` — `allow`, `deny`, or `passthrough`.
* `reason` — the policy reason (see table above).
* Bodies and header values are **never** recorded.

## Creating a short-lived CA per deployment

The proxy refuses to start without a pre-provisioned CA, and the CA should be
**short-lived and per-deployment**. Two options:

Option A — let mitmproxy generate it, then throw the container away:

```bash
# Run mitmdump briefly; it creates mitmproxy-ca.pem, -ca-cert.pem, -ca-key.pem
# in the confdir on first start, then Ctrl-C.
mitmdump --set confdir=/tmp/egress-ca
ls /tmp/egress-ca   # mitmproxy-ca.pem, mitmproxy-ca-cert.pem, mitmproxy-ca-key.pem, ...
```

Option B — build it with openssl (same layout: `mitmproxy-ca.pem` = key+cert
concatenation, which is what mitmproxy reads from `confdir`):

```bash
mkdir -p /tmp/egress-ca && cd /tmp/egress-ca
openssl req -x509 -newkey rsa:2048 -sha256 -days 1 -nodes \
  -keyout mitmproxy-ca-key.pem -out mitmproxy-ca-cert.pem \
  -subj "/CN=egress-proxy" -addext "basicConstraints=critical,CA:TRUE"
cat mitmproxy-ca-key.pem mitmproxy-ca-cert.pem > mitmproxy-ca.pem
```

Only `mitmproxy-ca-cert.pem` is distributed to the agent for trust; the key
stays in the proxy's CA dir.

## Wiring a deployment

Keep the agent on an **internal-only** network so the proxy is the only egress
path; put the proxy on that network plus one outbound-capable network.

```bash
docker network create --internal agent-egress
docker network create agent-egress-out   # NAT'd network (default bridge also works)

docker build -t egress-proxy .

docker run -d --name egress-proxy \
  --network agent-egress-out \
  -v "$PWD/policy.json:/etc/egress/policy.json:ro" \
  -v /tmp/egress-ca:/etc/egress/ca:ro \
  -v egress-audit:/var/log/egress-proxy \
  -e OPENMONO_EGRESS_POLICY=/etc/egress/policy.json \
  -e OPENMONO_EGRESS_CA_DIR=/etc/egress/ca \
  -e OPENMONO_EGRESS_LISTEN_PORT=8080 \
  egress-proxy

docker network connect agent-egress egress-proxy   # dual-homed: internal + outbound
```

Run the agent with its proxy env vars and a loopback-only `NO_PROXY`:

```bash
docker run -it --rm --network agent-egress \
  -e HTTP_PROXY=http://egress-proxy:8080 \
  -e HTTPS_PROXY=http://egress-proxy:8080 \
  -e http_proxy=http://egress-proxy:8080 \
  -e https_proxy=http://egress-proxy:8080 \
  -e NO_PROXY=127.0.0.1,localhost \
  -e NODE_EXTRA_CA_CERTS=/etc/egress/ca/mitmproxy-ca-cert.pem \
  -e REQUESTS_CA_BUNDLE=/etc/egress/ca/mitmproxy-ca-cert.pem \
  -e SSL_CERT_FILE=/etc/egress/ca/mitmproxy-ca-cert.pem \
  -v /tmp/egress-ca/mitmproxy-ca-cert.pem:/etc/egress/ca/mitmproxy-ca-cert.pem:ro \
  my-agent
```

Inside the agent image, trust the CA system-wide:

```bash
cp /etc/egress/ca/mitmproxy-ca-cert.pem /usr/local/share/ca-certificates/egress-proxy.crt
update-ca-certificates
```

Browsers (Chromium / Chrome) need the CA in the NSS trust store and an explicit
proxy flag:

```bash
certutil -d sql:$HOME/.pki/nssdb -A -t C,, -n egress-proxy \
  -i /etc/egress/ca/mitmproxy-ca-cert.pem
# then launch with:
#   chromium --proxy-server=http://egress-proxy:8080 ...
```

### Notes / limits

* Rate and request budgets are **per proxy process** (in-memory counters).
  Restarting the proxy resets them; running multiple proxy instances doubles
  the effective budget unless you coordinate state externally.
* The proxy sees plaintext of intercepted TLS traffic (the agent trusts its
  CA); design policies and audit storage accordingly.
* `allow_hosts` passthrough is by design uninspected: use it only for trusted
  internal infrastructure.

## Running the tests

```bash
python -m pip install -r requirements.txt
python -m pytest -q tests
```

Or inside the built image: `entrypoint.sh test` runs the same suite.
