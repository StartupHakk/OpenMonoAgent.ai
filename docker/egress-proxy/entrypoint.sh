#!/usr/bin/env bash
# Entrypoint for the agent egress policy proxy.
#
# Fail-closed rules:
#   * A CA directory (mitmproxy confdir containing mitmproxy-ca.pem) is
#     REQUIRED. mitmproxy must never silently create a CA at runtime.
#   * The policy file is NOT required here: a missing or invalid policy makes
#     the addon start in deny-all mode (see egress_policy.load_policy).
set -euo pipefail

if [ "${1:-}" = "test" ]; then
    exec python -m pytest -q /app/tests
fi

if [ -z "${OPENMONO_EGRESS_CA_DIR:-}" ]; then
    echo "egress-proxy: OPENMONO_EGRESS_CA_DIR is not set." >&2
    echo "egress-proxy: set it to a mitmproxy confdir that already contains mitmproxy-ca.pem." >&2
    exit 1
fi

if [ ! -f "${OPENMONO_EGRESS_CA_DIR}/mitmproxy-ca.pem" ]; then
    echo "egress-proxy: ${OPENMONO_EGRESS_CA_DIR}/mitmproxy-ca.pem not found." >&2
    echo "egress-proxy: refusing to start; a CA will never be auto-generated." >&2
    exit 1
fi

exec mitmdump \
    --mode regular \
    --listen-host 0.0.0.0 \
    --listen-port "${OPENMONO_EGRESS_LISTEN_PORT:-8080}" \
    --set confdir="${OPENMONO_EGRESS_CA_DIR}" \
    --set block_global=false \
    --set connection_strategy=lazy \
    -s /app/egress_addon.py \
    "$@"
