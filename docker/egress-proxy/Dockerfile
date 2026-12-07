FROM python:3.12-slim

ENV PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1

WORKDIR /app

COPY requirements.txt ./
RUN pip install -r requirements.txt

COPY egress_policy.py egress_addon.py entrypoint.sh ./
COPY tests/ ./tests/
RUN chmod +x /app/entrypoint.sh

# Build fails if the policy/addon tests fail.
RUN python -m pytest -q tests

# Audit log directory writable by the runtime user.
RUN useradd --create-home --uid 10001 egress \
    && mkdir -p /var/log/egress-proxy \
    && chown -R egress:egress /var/log/egress-proxy /app

USER egress

EXPOSE 8080

ENTRYPOINT ["/app/entrypoint.sh"]
