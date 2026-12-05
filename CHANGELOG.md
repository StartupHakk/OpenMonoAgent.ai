# Changelog

All notable changes to OpenMono.ai are documented here.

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

- **Banner and prompt-cache stability** — mode and host changes are sent as short session-state notices and the tool list stays constant, so the request prefix (and the server's prompt cache) is no longer invalidated mid-session.
- The web gateway default port is **47480** (`GATEWAY_PORT`); a local `web.gateway` URL still on the legacy port 7480 is migrated by `openmono start`.
