# Security Policy

## Supported versions

Security fixes are prioritized for the latest release on the `main` branch of [OpenMonoAgent.ai](https://github.com/StartupHakk/OpenMonoAgent.ai). If you are running an older build, please upgrade before reporting, or note the exact version / commit in your report.

## Reporting a vulnerability

**Please do not open a public GitHub issue for security vulnerabilities.**

Prefer one of these private channels:

1. **GitHub private vulnerability reporting** (preferred when enabled): use **Security → Report a vulnerability** on this repository.
2. **Email:** spencer@startuphakk.com with subject line starting with `[SECURITY]`.

Include as much of the following as you can:

- Description of the issue and potential impact
- Steps to reproduce (PoC, commands, configs)
- Affected component (agent, Docker sandbox, VS Code extension, install scripts, relay / inference path, docs tooling, etc.)
- Version, commit SHA, OS, and whether you used local inference or the optional secure relay
- Whether you believe the issue is already being exploited

You should receive an acknowledgment within **3 business days**. We aim to provide a status update within **10 business days** after acknowledgment. Complex issues may take longer; we will keep you informed.

## Scope

In scope examples:

- Remote or local code execution via the agent, tools, MCP integrations, or installers
- Docker sandbox escape or unintended host access
- Privilege escalation, path traversal, or unsafe defaults that bypass permission gates
- Secrets leakage (tokens, keys, transcripts) through logs, telemetry, or network paths
- Issues in the optional secure anonymous inference relay path that weaken confidentiality, integrity, or the no-store / no-train commitments
- Supply-chain issues in release artifacts, install scripts, or dependency pinning that a maintainer can reasonably fix in this repo

Out of scope examples (still welcome as normal issues or discussions when appropriate):

- Vulnerabilities only in third-party models, GPUs, or host OS configuration outside our control
- Denial of service that requires already having full local control of the machine
- Social engineering of end users
- Reports that require privileged access you already have on your own machine with no additional impact

## Safe harbor

We will not pursue legal action against researchers who:

- Make a good-faith effort to avoid privacy violations, destruction of data, and interruption of service
- Do not exploit the issue beyond what is needed to demonstrate it
- Report the issue privately and give us a reasonable time to fix before public disclosure
- Do not use the finding for anything illegal

## Disclosure

We prefer coordinated disclosure. Please do not publish exploit details until we have shipped a fix or agreed on a disclosure date, except where required by law or by a clear, ongoing active threat that cannot wait.

## Security posture (high level)

OpenMonoAgent is designed so that:

- The ACP server (port 7475, used by the VS Code / Cursor extension) binds to loopback, requires a per-container bearer token (new on every start, mode 0600, see below), and rejects non-local `Host` / `Origin` headers. POST requests must use `Content-Type: application/json`, as must PUT, PATCH and DELETE requests that carry a body. See [ACP server access control](#acp-server-access-control).
- Inference backend API keys are stored in `~/.openmono/backend-secrets.json` (0600), not in `backends.json`
- The Docker llama-server publishes on loopback (`INFERENCE_BIND=127.0.0.1`) by default, plus the docker bridge IP on Linux (never the LAN). The gateway and launcher-started agents reach it on the compose network and the relay tunnels from loopback; set `INFERENCE_BIND=0.0.0.0` in `docker/.env` only when another machine must reach the model port directly (see [DEPLOYMENT-MODES](DEPLOYMENT-MODES.md))
- The inference key reaches the Docker llama-server and the web gateway as a file, never as a container environment variable: `docker/.llama-api-key` (0600, beside `docker/.env`, never in the `~/.openmono` that agents mount) is mounted as the `llama_api_key` compose secret, read by llama-server with `--api-key-file` (`LLAMA_ARG_API_KEY_FILE`) and by Caddy with a file placeholder. A one-shot `llama-key-check` service refuses to let either start while the file is empty, since llama-server would then accept any request. The launcher and installers write the file whenever they write `LLAMA_API_KEY` to `docker/.env`, and recreate the containers after a rotation.
- The web gateway publishes on loopback (`GATEWAY_BIND=127.0.0.1`) by default, so it is not reachable from the local network. Agents started by the launcher reach it as `http://caddy:8080` on the shared network; agents started with plain `docker run` (the editor extension) use `host.docker.internal:<GATEWAY_PORT>`, which Docker Desktop routes to loopback and which, on Linux, resolves to the docker bridge IP — the launcher therefore also publishes on that IP (never on the LAN). Set `GATEWAY_BIND=0.0.0.0` in `docker/.env` only when other machines must reach the gateway directly
- The API key is never put in a container's environment (where `docker inspect` would show it): the launcher, compose file, host bridge and editor extension start agents without it, and the agent reads `llm.api_key` and the per-backend keys from the bind-mounted `~/.openmono` (`settings.json`, `backend-secrets.json`). An `OPENMONO_API_KEY` set in the environment of a process the agent runs in still works, but spawners no longer forward it
- A project's `.openmono/settings.json` cannot start processes, run hooks, approve tools or redirect traffic until you trust that workspace. `mcp_servers`, `hooks.*`, `tools.bash.pre_exec_hook`, permission `allow` rules and every endpoint, key, gateway, provider and preset-endpoint field are held; an interactive start shows exactly what would run or where traffic would go and asks Trust / Run without / Cancel, and headless or ACP-only starts ignore them with a warning. Trust is bound to the workspace path and a sha256 of those fields in `~/.openmono/trusted-workspaces.json` (0600), so any change asks again. Project prompt overrides (`.openmono/system-prompt.md`, `.openmono/plan-prompt.md`) and the validation scripts of workspace playbooks are covered by the same trust and digest: they are not applied or run until the workspace is trusted, and a file added or changed afterwards is held again. See [Workspace trust](CONFIG.md#workspace-trust)
- The trust store and the user-level `settings.json` are mounted read-only into agent containers (compose, launcher, host bridge, wrapper), so code the agent runs cannot trust a workspace for itself or add user-level MCP servers and hooks. Trust is granted and revoked on the host only (the interactive prompt on the host, `openmono config trust grant|revoke`, or an editor's native confirmation that writes the host store). The ACP API reports trust status read-only (`GET /api/v1/workspace/trust`) and has no route that changes it. What the agent may change on its own lives in a separate `~/.openmono/preferences.json`, read through an allowlist (git profiles and `git.default`, the context checkpoint and compaction thresholds): any other key there is ignored with a warning, values are type- and size-checked, there are no includes, and a symlink out of the data directory is refused, so a sandbox write cannot add hooks or MCP servers, change an endpoint or widen permissions. Backends and backend keys follow the same rule: `settings.json`, `trusted-workspaces.json`, `backends.json` and `backend-secrets.json` live in `~/.openmono-config/`, which agent containers mount read-only as one directory (a single-file bind mount would hide host-side atomic writes from running sessions). The directory sits beside `~/.openmono`, not inside it, because containers mount `~/.openmono` read-write and a sandbox could otherwise pre-create it. Inside the container the ACP backend write routes, `config backends` writes and `/models add|edit|remove|gateway` are refused with the host command to run; listings show only whether a key is stored. The old file names in `~/.openmono` become symlinks for older tools and are never read once the directory is in use; a replaced link is set aside at the next launch. No ACP route writes settings.json or trust `OPENMONO_TRUST_WORKSPACE=1` trusts every workspace; the agent warns at every start while it is set
- The host daemon (`openmono host daemon`) listens on loopback and the docker bridge only. It refuses a `Host` header that is not loopback or one of those bound addresses (the port must be the daemon's port), so a DNS-rebinding page cannot read `/ping` or `/status`. It refuses requests that carry a browser `Origin` other than loopback or a cross-site `Sec-Fetch-Site`, and requires `Content-Type: application/json` on every POST, so a web page cannot reach it with a simple `text/plain` or form post. The pair secret, admin secret and session tokens compare in constant time. Pairing still needs your approval, a live invite or the pair secret
- The coding agent and project working tree stay under the user's control
- Destructive or sensitive tool actions should go through permission gates
- Agent execution prefers Docker sandbox isolation by default
- Optional inference via StartupHakk-hosted hardware uses a secure anonymous relay path intended **not to store or train on user data**

Threat modeling and hardening of these boundaries is ongoing. Security reports help that work.

### ACP server access control

This is security hardening for the agent-control API the editor extension uses.

**What the token protects against.** Every `/api/v1/*` request must send `Authorization: Bearer <token>` with the value from that container's `acp.token`. Together with the `Host`, `Origin` and content-type checks, this keeps out:

- other local users, and local processes that cannot read your `~/.openmono` directory
- web pages open in your browser, including DNS-rebinding pages that resolve their own name to `127.0.0.1`
- the network: the server listens on loopback only (inside a container, a relay forwards the published port to that loopback listener, and the same checks apply)

**What it does not protect against.** Anything that can read the token file can call the API. That includes code running as your user on the host and, in particular, code running inside the agent's own container: the agent's shell and tools run there and can read the token. The token is not a sandbox boundary between the agent and its own API. For that reason the API never grants workspace trust: `GET /api/v1/workspace/trust` only reports it, and trust changes happen on the host.

**Host header.** Loopback names (`localhost`, `127.0.0.1`, `::1`) are always accepted on the server's ports. Extra names, such as a container name another container uses to reach the agent, can be added with `acp_server.allowed_hosts` in the user settings file or `OPENMONO_ACP_ALLOWED_HOSTS`. Entries are exact host names, matched case-insensitively; wildcards are rejected, the list is empty by default, and a project's `.openmono/settings.json` cannot add to it. The port must still be one the server answers on. A rebinding page's own domain never matches.

**Content type.** A browser can send a cross-site POST with a simple content type such as `text/plain` without asking the server first (no CORS preflight), so every POST must be `application/json`, including POSTs with no body (send `{}`). Cross-site PUT, PATCH and DELETE always trigger a preflight, so they need `application/json` only when they carry a body (`Content-Length` above zero or a chunked body). A bodyless `DELETE /api/v1/sessions/{id}` or `PUT /api/v1/backends/{name}/default` needs only the token.

**Per-container tokens.** Each agent start generates a new token and writes it (`0600`) only to that container's own token directory (`~/.local/state/openmono/acp/port-<port>/` on the host, mounted at `/run/openmono/acp` in that one container) — never to the shared `~/.openmono` that every container mounts, and never to the environment, where `docker inspect` would show it. Clients keep it in memory. A restart rotates it, and one container's token is rejected by every other container. The old shared `~/.openmono/acp.token` and `OPENMONO_ACP_TOKEN` are no longer used; an existing file is left untouched on the host, and the wrapper and the VS Code extension hide it from the container with a read-only `/dev/null` mount (as they do for `host-bridge.json`). Delete it whenever you like.

**Backend keys.** API keys live in `backend-secrets.json` (0600) beside `backends.json`. Writes go to a 0600 temp file that is renamed into place, and they merge rather than replace: entries the writer did not load are kept. A secrets file that cannot be parsed is never overwritten; a one-time `backend-secrets.json.bak` copy is kept and saves fail with an error until the file is fixed or moved aside. During migration from an older `backends.json`, an existing secrets entry wins over a legacy `api_key`, and the legacy field is removed only after the key is stored. A `settings.json` that still has `llm.api_key` is backed up (0600) and then the key is removed from both the live file and that backup once the value is in the secrets file. Layout copies under `backups/` are scrubbed the same way.

The secrets file is not encrypted. The agent reads it from inside a container that bind-mounts the directory, and the install scripts read it with `jq`. A key that both can decrypt has to live where both can read it. An OS keystore (DPAPI, Keychain, libsecret) is not available the same way on Linux, macOS and inside the agent container, and a key file sitting next to the secrets file is the same boundary as mode 0600. The file stays owner-only.

## Preferred languages

English is preferred for security reports.
