# Changelog

All notable changes to OpenMono.ai are documented here.

## [Unreleased]

### Added

- **Per-backend web gateway** — a backend entry can carry `web_gateway`; WebSearch and WebFetch resolve the gateway and its key from the session's active backend on every call (backend gateway → global `web.gateway` → `llm.endpoint` → direct providers), so concurrent sessions route independently and a rejected route falls through. Gateway keys live in `backend-secrets.json` (`<backend>@web_gateway`, global `@web_gateway`); the ACP backends API accepts `web_gateway` / `web_gateway_key` and lists only the URL and `has_web_gateway_key`. `web.endpoint_as_gateway=false` turns off the `llm.endpoint` fallback.

- **Backend gateway fields everywhere** — `openmono config backends add` takes `--web-gateway` / `--web-gateway-key`, the new `openmono config backends set NAME` edits any field of an existing backend, `list` shows the gateway URL and key presence, and `remove` drops the gateway key. The TUI gains `/models add … --web-gateway=URL` and `/models gateway NAME URL|none`. All paths share one URL check and keep keys in `backend-secrets.json` only.

### Changed

- **Per-container ACP token** — the ACP server now generates a fresh token on every start and writes it (0600) only to that container's own token directory (`~/.local/state/openmono/acp/port-<port>/`, mounted at `/run/openmono/acp`; `OPENMONO_ACP_TOKEN_DIR` names the directory, never the token). The extension, the host bridge and `acp-smoke.sh` read it into memory for the port they connect to. A restart rotates it and one container's token is rejected by another. The shared `~/.openmono/acp.token` and `OPENMONO_ACP_TOKEN` are retired: no longer read or written, and an existing file is left in place (the wrapper and the extension hide it from the container with a read-only `/dev/null` mount).

### Fixed

- **macOS Prism build embeds the right web UI** — without npm, the fork's UI step asked the HF bucket for `b<commit count>` (`b1` in our shallow clone, `b10772` in a full one; neither exists) and fell back to `latest`, whose layout changed upstream at b12538 (2026-11-19) and fails the fork's `llama-ui-embed` check ("missing bundle[hash].js"). The installer now pins the UI build the fork actually carries (upstream `b10615`, its merge base) with its sha256 next to the fork ref, fetches and verifies it, and places it in `tools/ui/dist`, which the fork embeds first. Only if it cannot be fetched (or a custom `OPENMONO_PRISM_REF` has no `OPENMONO_PRISM_UI_VERSION`) does it build API-only, with a warning.

- **Session model follows its backend** — switching a session to another backend without naming a model now adopts what that backend serves (its `default_model` when served, else the first advertised model, else the configured `default_model`) instead of keeping the previous backend's model. A new session on a named backend starts from that backend's model, and the backend is fixed before the session is synced, so a backend that rejects the key no longer leaves the process-default model on the session.

- **host-bridge enables host mode for real** — `--task`, `--acp` and the interactive bridge now turn host mode on in the agent session through the ACP host toggle (pairing with the host daemon) and exit with an error naming the fix when it cannot be enabled, instead of showing HOST:ON over a sandboxed session. `--no-host` opts out; `--host-timeout` bounds the wait for pairing approval. Root/sudo host-command requests are never auto-approved by the bridge.

### Security

- **Keys without the command line** — `openmono config backends add|set|set-key` take `--key-file PATH` / `--key-stdin` (and `--web-gateway-key-file` / `--web-gateway-key-stdin`), and `openmono config set llm.api_key|web.gateway_key` take `--key-file` / `--key-stdin` (hidden prompt on a terminal), so keys stay out of shell history and the process list. The launcher now passes keys to `jq` via the environment and to `curl` via a config on stdin instead of argv. Help, setup hints and docs recommend the new forms; inline keys still work and print a reminder.

- **Pair secret hidden from the sandbox in every launch path** — `docker/openmono-wrapper.sh` now mounts `/dev/null` over `~/.openmono/host-bridge.json` like docker-compose.yml (host-bridge's `compose run` already inherited it), and seeds a missing file as `{}` so Docker does not create an empty one. `tests/scripts/test-host-bridge-shadow.sh` guards all paths.

- **Default key moves to the secrets file** — `llm.api_key` is migrated from `settings.json` into `backend-secrets.json` (`default`, 0600) on agent start, idempotently and after a timestamped 0600 backup; a conflicting key already in the secrets file is reported, not overwritten. `openmono config set llm.api_key` and every launcher/installer writer now store it there. Setting up the gateway stores its bearer as the global gateway key (`web.gateway_key`) and no longer overwrites an existing default key.
- **Native llama-server binds loopback** — the macOS native launcher starts llama-server on `127.0.0.1` by default (override with `inference.host` or `OPENMONO_INFERENCE_HOST`; a non-loopback bind warns and requires a key) and passes the key with `--api-key-file` (0600, beside `docker/.env`) instead of `--api-key` on the command line. Its health checks send the key through a curl config on stdin rather than `-H` on the command line, and a `LLAMA_API_KEY` exported in the calling shell is no longer inherited by the server as an extra accepted key.

## [1.10.1] - 2026-12-05

### Security

- **ACP authentication** — the ACP server requires a local bearer token (`~/.openmono/acp.token`, mode 0600, or `OPENMONO_ACP_TOKEN`) on every endpoint, including discovery. Requests are checked against an exact allowed-hosts list for `Host` (DNS-rebinding protection) and foreign `Origin` headers are rejected. State-changing requests must send `Content-Type: application/json` (cross-site `text/plain` posts are refused). ACP always binds loopback inside the container.
- **Backend secrets file** — backend API keys move out of `backends.json` into `backend-secrets.json` (mode 0600). Existing keys are migrated on first load; an unreadable secrets file is never overwritten. Temp files are created under umask 077.

> **After upgrading, run `openmono config backends list` and remove any entry you do not recognize** (`openmono config backends remove <name>`). Earlier versions accepted unauthenticated backend changes from local web pages.

### Added

- **Live context size** — the context window is re-measured from the server at the start of every turn and before every retry (including retries after a context overflow or a 4xx). A shrink triggers a fold before the next request; a failed probe keeps the last known value and never fails a turn; an explicit `context_size` still caps the window. Sessions re-measure on backend switch and on resume instead of using a stored value.
- **Mid-turn compaction** — long tool-heavy turns fold earlier steps into rolling checkpoints while the active task stays pinned, instead of overflowing.
- **Oversized-input chunking** — user input larger than the window is spilled and summarized in chunks rather than rejected.
- **Vision / mmproj guard** — images sent to a model without a loaded projector are dropped with a notice instead of failing the request.
- **Reasoning-level probing** — supported thinking levels are probed from the server and reported per session; unsupported `reasoning_effort` values are recovered from automatically.

### Changed

- **Gateway binds to loopback by default** — the web gateway publishes on `127.0.0.1` (`GATEWAY_BIND`, set `0.0.0.0` to serve other machines). On Linux `openmono start` also publishes on the docker bridge IP so `docker run` agents using `host.docker.internal` keep working. Existing installs: recreate the gateway (`openmono restart`) to apply.
- **Banner and prompt-cache stability** — mode and host changes are sent as short session-state notices and the tool list stays constant, so the request prefix (and the server's prompt cache) is no longer invalidated mid-session.
- **API key kept out of container environments** — the launcher, compose file and host bridge no longer pass `OPENMONO_API_KEY` to the agent container (it was readable with `docker inspect`). The agent reads `llm.api_key` from the mounted `~/.openmono/settings.json`, which also works with older images. If you relied on exporting `OPENMONO_API_KEY` to the launcher, set the key with `openmono config set llm.api_key <key>` or `openmono config backends set-key <name> <key>` instead.
- The web gateway default port is **47480** (`GATEWAY_PORT`); a local `web.gateway` URL still on the legacy port 7480 is migrated by `openmono start`.
