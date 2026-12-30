# Configuration

## CLI commands

Commands are grouped by which box they run on.

### Any box

| Command | Description |
|---------|-------------|
| `openmono setup [--full\|--inference\|--agent] [--gpu\|--cpu] [--model=NAME] [--vision=on\|off] [--options]` | Install and configure a box role |
| `openmono config <list\|get\|set\|unset> [key] [value]` | Read/write `~/.openmono/settings.json`. `llm.endpoint`, `llm.model`, `llm.context_size` and `llm.api_key` are the **default backend's** connection: they are read from and written to `backends.json` / `backend-secrets.json` (same code path as `config backends set`), not stored in `settings.json` |
| `openmono config backends <list\|add\|set\|remove\|set-default\|set-key\|ensure-managed>` | Read/write `backends.json` (inference backends) in `~/.openmono-config/`. API keys are stored in `backend-secrets.json` (0600), not in `backends.json` |
| `openmono config backend <add\|remove\|default\|list\|set\|set-key>` | Short form of `config backends`, run on the host |
| `openmono config migrate --layout` | Move settings, trust and backends files to `~/.openmono-config/` (the launcher does this before a session) |
| `openmono config migrate [--dry-run\|--rollback]` | Run (or preview, or undo) the one-time move of the connection fields into the backend files; see [One connection model](#one-connection-model) |
| `openmono config set llm.api_key\|web.gateway_key --key-file PATH\|--key-stdin` | Store a key without putting it on the command line (see [Passing keys](#passing-keys)) |
| `openmono help` | Show help |

### Agent box

| Command | Description |
|---------|-------------|
| `openmono agent [--host\|--sandbox] [--git-profile <name>]` | Run the coding agent in the current directory; `--git-profile` selects a git auth profile for the session |
| `openmono graph [path]` | Build the code-review-graph index for a project |
| `openmono graphify [path]` | Build the Graphify knowledge graph for a project |

### Inference box — llama-server lifecycle

| Command | Description |
|---------|-------------|
| `openmono start` | Start llama-server in the background |
| `openmono stop` | Stop llama-server (`docker compose down`) |
| `openmono restart` | Restart llama-server |
| `openmono logs` | Tail llama-server logs |
| `openmono status` | Show container, GPU, and model status |

### Inference box — frpc tunnel (dual-box only)

| Command | Description |
|---------|-------------|
| `openmono tunnel setup` | Install frpc + systemd unit (prompts for relay signup values) |
| `openmono tunnel start` | Start the frpc tunnel |
| `openmono tunnel stop` | Stop the frpc tunnel |
| `openmono tunnel restart` | Restart the frpc tunnel |
| `openmono tunnel status` | Show tunnel state and configured target |
| `openmono tunnel logs` | Tail frpc logs (`journalctl -u frpc`) |

The frp client version used by `openmono tunnel setup` is configurable in
settings.json at `frp.version` (e.g. `openmono config set frp.version 0.71.1`).
It defaults to `0.71.1` when unset, and the `FRP_VERSION` environment variable
overrides it for a single run.

### Upgrade & component versioning

| Command | Description |
|---------|-------------|
| `openmono upgrade` | Reconcile all installable components to their pinned versions |
| `openmono upgrade --check` | Report what would change (components and a new default model) without applying it |
| `openmono upgrade --switch-model` | Switch to this hardware's new default model without asking |

`openmono upgrade` is a **component-aware reconciler**. It checks the repo
code for updates, then ensures every installable component on the box matches
its pinned version. It only updates components that are actually installed;
it never touches relay.json, frpc.toml or API keys, and it changes the model
(settings.json model choices, model GGUF files) only after you say yes (see
"New default model" below).

**Pinned components:**

| Component | Pinned in | What it controls |
|-----------|-----------|------------------|
| frp | `versions.json` → `frp` | frpc tunnel client version |
| llama | `versions.json` → `llama_*` / `prism_*` | llama.cpp server image (cuda/vulkan/cpu) or Prism fork (Bonsai) |
| strata | `versions.json` → `strata` | Strata inference backend image |
| agent | `versions.json` → `agent` | Agent Docker image (rebuilt only when code changes) |
| caddy | `versions.json` → `caddy` | Caddy gateway image |
| searxng | `versions.json` → `searxng` | SearXNG private search image |
| scrapling | `versions.json` → `scrapling` | Scrapling anti-bot scraper image |

**Per-box version lock (`~/.openmono/versions.json`):**

Each box maintains a lock file at `~/.openmono/versions.json`. Every component
has an entry of the form `{ "version": <string>, "status": <string> }`:

- `"version"` — the concrete ref actually installed on this box (e.g.
  `"searxng/searxng:2026.10.30-ffa88e3ba"` or `"latest"`).
- `"status"` — either `"latest"` or `"pinned"`:
  - `"latest"`: the component tracks the repo catalog pin. On each `openmono
    upgrade`, the reconciler refreshes it to whatever `versions.json` says.
    This is the default for all components after a fresh install.
  - `"pinned"`: the user has explicitly locked this component to a specific
    value. `openmono upgrade` **skips** it (reports it as "locked (skipped)").
    To unlock, set the status back to `"latest"` or change the version to
    `"latest"`.

To pin a component, edit `~/.openmono/versions.json` directly:

```bash
# Pin searxng to a specific version (upgrade will skip it):
jq '.searxng = { version: "searxng/searxng:2025.11.6-7af922c9d", status: "pinned" }' \
   ~/.openmono/versions.json > /tmp/vj && mv /tmp/vj ~/.openmono/versions.json

# Un-pin (resume tracking the catalog):
jq '.searxng = { version: "latest", status: "latest" }' \
   ~/.openmono/versions.json > /tmp/vj && mv /tmp/vj ~/.openmono/versions.json
```

The box file is **auto-created** on both `openmono setup` and `openmono
upgrade` (self-healing: if the file is missing or malformed, it is re-seeded
without clobbering any user-pinned values).

**Prism (Bonsai) detection:**

A box running the Bonsai (Prism) backend is detected by the `MODEL_NAME` in
`docker/.env` matching `*Ternary-Bonsai*`. The reconciler pins these boxes to
the `prism_cuda` / `prism_vulkan` catalog keys (not the stock `llama_*` keys)
and **never** replaces a live Prism image with a stock llama.cpp image — the
stock image rejects the ternary packings and the `--no-mmap` flag that the
Prism override passes, which would crash-loop the box. (Stock Vulkan overrides
use `--load-mode` instead: llama.cpp b10875 and newer refuse `--no-mmap`.
`openmono upgrade` swaps the `--no-mmap` line of an older stock Vulkan override
for `--load-mode ${LLAMA_LOAD_MODE:-none}`, or the saved Qwen4 780M row's mode,
after a timestamped `.bak` copy beside it; Prism and unknown builds are left
alone.)

On the Radeon 780M, the December 2026 default on a Ryzen 9 7940HS brick with 32 GB RAM is Muse Glimmer 1.5 30B on llama.cpp Vulkan RADV, served from the upstream Docker image on Linux. The opt-in Qwen4 780M rows load the model with `--load-mode mmap --lazy-mode on`, as measured. Stock Qwen on the iGPU uses `none` (the old `--no-mmap`). To change it, set `LLAMA_LOAD_MODE` in `docker/.env` (`none` or `mmap`; llama.cpp b10875 and newer).

**New default model:**

A release can change what a fresh `openmono setup` installs on a machine (for
example Muse Glimmer 1.5 30B on a Ryzen 9 7940HS brick with 32 GB RAM). An
upgraded box keeps its model unless you agree to switch, because moving the
llama.cpp image and config underneath the old model is what can break a box.
Right after the code pull, before any component is touched, `openmono upgrade`
asks the selector setup uses (`scripts/qwen4.sh decide` over
`scripts/qwen4-profiles.json`) what it would install here, and compares that
with the installed model or Qwen4 profile:

- **Unchanged:** nothing new happens.
- **Changed, on a terminal:** it shows the current model, the new one, the
  download size and why, and asks `Switch to the new model now? [y/N]`
  (default No). A Qwen4 Strata box on its row but without the draft layer
  (MTP) is offered the draft layer the same way.
- **Yes (or `--switch-model`):** the new model is downloaded first through
  setup's own prepare path (for Qwen4 Strata rows including the draft layer)
  while the current server keeps running. A failed download restores every
  state file and leaves the box as it was. Then the image, model and config
  switch together, with one restart, and the server is checked.
- **No, or no terminal:** the model stays, the usual image + config refresh
  (with the `--no-mmap` repair) runs, and one line names the command to switch
  later: `openmono upgrade --switch-model`. A No is remembered for that model,
  so the next upgrade does not ask again (`--switch-model` still works).
  `OPENMONO_UPGRADE_INTERACTIVE=0` never asks; `=1` asks without a terminal.
- **Locked:** a pinned `llama` (or `strata`) component in
  `~/.openmono/versions.json` also locks its model. Upgrade says so and does
  not offer the switch until it is unlocked.
- **A different backend:** a switch that would move the box between
  llama.cpp and Strata (or off the RTX 3060 Strata CLI profile) is left to
  `openmono setup`; upgrade prints that command.

If you upgrade from a version without this check, the upgrade that brings it
in still runs the old code; run `openmono upgrade` once more to get the
question.

**Health check and rollback:**

After any llama-server or Strata restart, upgrade waits for `/health`
(`OPENMONO_UPGRADE_HEALTH_TIMEOUT`, default 600 s, for large models) and
sends a one-token completion. On a failure it restores the previous image tag
and the `.bak.<timestamp>` copies of `docker/.env`, the override and (after a
model switch) `settings.json` and the Qwen4 state files, restarts once more,
and reports the component as `rolled back` in the final report. The backups
stay beside the files.

**What `openmono upgrade` does (in order):**

1. Pulls the latest code from the current branch (skipped if already current,
   but the reconciler still runs).
2. Seeds the box lock file if missing.
3. Checks for a new default model; asks, and on yes downloads it (see above).
4. Reports which components are user-locked (skipped).
5. Refreshes frpc to the pinned version (Homebrew on macOS, binary download on
   Linux).
6. Refreshes the llama-server image to the pinned ref (pulls + force-recreates
   the container, then the health check), or applies the accepted model switch
   (image + model + config, one restart, then the health check).
7. Refreshes caddy and searxng images (if installed).
8. Applies an accepted Qwen4 Strata switch (one restart, then the health check).
9. Re-applies inference config from settings.json to `docker/.env` (if drifted).
10. Prints a component report: `updated`, `up to date`, `locked (skipped)`,
    `skipped (run manually)` or `rolled back`.

The agent Docker image is **rebuilt only when code has actually changed**; if
the code is already at the upstream pin, no rebuild occurs.

### Global flags

| Flag | Description |
|------|-------------|
| `--verbose`, `-v` | Enable verbose/debug output (forwarded to the agent) |

### Examples

```bash
openmono setup                    # First-time single-box setup (auto-detects GPU)
openmono setup --cpu              # Force CPU mode
openmono start                    # Start llama-server
openmono agent                    # Run agent in current directory
openmono --verbose                # Run agent with LLM debug output
WORKSPACE=/my/repo openmono agent # Run agent against a specific repo
openmono graph /path/to/project   # Index a project for code search
```

For the dual-box walkthrough, see [SETUP.md → Dual-box setup](SETUP.md#dual-box-setup).

---

## Settings

Settings are loaded in this order, each layer overriding the previous:

1. Built-in defaults
2. `~/.openmono-config/settings.json` (`~/.openmono/settings.json` before the move, see
   [Configuration directory](#configuration-directory-openmono-config)) — user-level. Holds
   every security-sensitive setting (endpoints and keys, providers and presets, hooks, MCP
   servers, permissions, gateways) and is read-only inside agent containers
3. `~/.openmono/preferences.json` — user preferences the agent may change, **allowlisted
   keys only** (see [User preferences](#user-preferences-preferencesjson)). For those keys it
   overrides settings.json, which stays as a read-only fallback
4. `.openmono/settings.json` — project-level (in cwd). Fields that run commands, redirect
   traffic or allow tools without asking apply only once the workspace is trusted (see
   [Workspace trust](#workspace-trust)). A project never sets `git`
5. `--config <path>` — load settings from a specific file
6. Environment variables (for git: `OPENMONO_GIT_PROFILE` selects the session's profile
   ahead of `git.default`)
7. CLI flags (`--model`, `--endpoint`, `--git-profile`, etc.) — highest priority

### User preferences (`preferences.json`)

`~/.openmono/preferences.json` is the writable half of the user config: the `/git add` wizard,
the extension's Git panel (ACP git routes) and `openmono config set` for these keys write it on
the host and inside agent containers. It accepts only this allowlist:

| Key | Type and limits |
|---|---|
| `git.default` | profile name: letters, digits, `-`, `_`, at most 32 |
| `git.profiles.<name>` | at most 32 profiles; fields `label`, `type` (`ssh` or `https`), `ssh_key` (`~/.ssh/<file>`, `openmono://git-profiles/<file>` or an absolute path; confined to `~/.ssh` or the data dir at use), `token`, `token_env` (an env var name), `host` (a plain hostname), `user`, `email`; strings up to 1024 characters, no control characters |
| `context.checkpoint_pct`, `context.compact_pct` | number between 0 and 1 (exclusive) |

```jsonc
{
  "version": 1,
  "git": {
    "default": "work",
    "profiles": { "work": { "type": "ssh", "ssh_key": "~/.ssh/id_ed25519_work", "user": "Jane Dev", "email": "jane@work.dev" } }
  },
  "context": { "checkpoint_pct": 0.65, "compact_pct": 0.8 }
}
```

- **Anything else is ignored with a warning and never merged** — hooks, MCP servers, permissions,
  `llm`, providers, presets, gateways, unknown profile fields (a stored `passphrase`), `include`-style
  keys. There are no include, import or path-indirection features.
- **File checks:** at most 64 KB; a malformed file or one whose top level is not an object is ignored
  with a warning (settings.json still applies); a symlink is followed only when it resolves to a file
  inside `~/.openmono`. When a write finds an unusable file it moves it aside to
  `preferences.json.bad-<timestamp>` and starts a new one; a write never follows a symlink.
- **Writes** are atomic: an owner-only (`0600`) temp file in `~/.openmono`, fsync, then rename, under an
  advisory lock (`~/.openmono/.preferences.json.lock`). The file is never bind-mounted on its own (a
  rename cannot replace a single-file bind mount, and a container keeps the old inode after a host-side
  rename); containers reach it through the read-write `~/.openmono` mount, so both sides see every write.
  Each write keeps only allowlisted keys, so a key planted by hand disappears on the next write.
- **Reload:** a running agent re-reads the file when its modification time or size changes, at safe
  points (the start of each turn, and the ACP git profile list).
- **Migration:** on the host (CLI start, `openmono config set|migrate`, the launcher and the wrapper
  before a sandbox starts, the host bridge before it starts its container) git profiles, `git.default`
  and the two thresholds move from settings.json to preferences.json. settings.json is first copied to
  `settings.json.bak-preferences-<timestamp>` (`0600`). Values already in preferences.json win, profiles
  merge by name, a legacy `passphrase` is dropped, and a profile that fails the allowlist (for example a
  name with a dot) stays in settings.json, where it still works as a fallback. Run it by hand with
  `openmono config migrate --preferences`. Inside a container nothing is migrated and settings.json is
  only read.
- **Inside a container,** `openmono config set` for any other key fails with a message naming the host
  command (`openmono config set <key> <value>` on the host). Removing a profile that only settings.json
  defines fails the same way (`openmono config unset git.profiles.<name>` on the host).

### Workspace trust

A project's `.openmono/settings.json` comes with whatever repository you cloned. These fields in
it are **held** until you trust that workspace:

| Field | Why |
|-------|-----|
| `mcp_servers` | starts a process or connects to a remote server |
| `hooks.session_start`, `hooks.pre_tool_use`, `hooks.post_tool_use` | runs shell commands |
| `tools.bash.pre_exec_hook` | runs before every Bash command |
| `permissions.tools.*.allow` | approves tool calls without asking |
| `llm.endpoint`, `llm.api_key`, `web.gateway`, `providers`, `model_presets.*.endpoint` / `.api_key` | chooses where prompts, code and your keys are sent |

The same trust covers two kinds of repository files, even when the project has no settings file:

| File | Why |
|------|-----|
| `.openmono/system-prompt.md`, `.openmono/plan-prompt.md` (project prompt overrides) | replace the agent's instructions |
| validation scripts of workspace playbooks (`script:` steps under `.openmono/playbooks/`) | run in bash without a permission prompt |

Their sha256 is part of the trust digest. A held prompt override is not applied (your global override in
`~/.openmono` or the built-in prompt is used instead), and a held playbook script is not run: the step
stops with `script_held` and says why. A file added or changed after the workspace was trusted is held
until you trust it again. Playbooks in `~/.openmono/playbooks` are yours and are not affected. A workspace
without these files keeps its existing trust entry.

Every other field (sampling, `deny` and `ask` rules, context and logging knobs, …) merges as before,
and the user-level `~/.openmono/settings.json` (and `--config`) never needs trust.

- **Interactive start** (TUI or classic): before the model probe, MCP start-up, hooks and warmup,
  the agent lists exactly what the project would run or where it would send traffic, and asks
  **Trust** / **Run without** / **Cancel**. *Trust* saves the decision; *Run without* ignores the
  held fields for this run; an empty answer or closed input means *Run without*.
- **Headless or ACP-only** (the editor extension, `--acp-only`, redirected input): never waits for an
  answer. The held fields are ignored with a warning.
- `--trust-workspace` or `OPENMONO_TRUST_WORKSPACE=1` applies them for that run without asking (for
  CI). Nothing is saved. **`OPENMONO_TRUST_WORKSPACE=1` trusts every workspace**, including repositories
  you have not read: never put it in a shell rc file. While it is set, every start and
  `openmono config trust list` print a warning.
- Trust is stored in `~/.openmono/trusted-workspaces.json` (0600) as the canonical workspace path
  (inside the agent container, the host path the launcher passes) → a sha256 of the held fields and
  files, never the values themselves. **Any change to a held field or file asks again.**
- **Manage it from the host** with `openmono config trust`:

  ```bash
  openmono config trust list                 # trusted workspaces ('*' marks this folder)
  openmono config trust status               # what this folder holds, and whether it is trusted
  openmono config trust grant [--yes]        # review this folder's held items and trust them
  openmono config trust revoke               # forget this folder (or: revoke <path> | revoke --all)
  ```

  Restart the agent after a change. With the Docker launcher, `list` and `revoke` edit the host file
  directly; `status` and `grant` run the agent binary once in a throwaway container (no network,
  workspace read-only) so the digest is computed exactly as the agent computes it.
- **Read-only inside agent containers.** The compose file, the launcher, the host bridge and
  `docker/openmono-wrapper.sh` mount `trusted-workspaces.json` and the user-level `settings.json`
  read-only over the `~/.openmono` mount (and set `OPENMONO_SETTINGS_READONLY=1`), so code the agent
  runs cannot trust a workspace for itself or add user-level MCP servers and hooks. Answering **Trust** at the prompt inside a container
  applies the settings for that run and tells you to run `openmono config trust grant` on the host to
  remember it. Settings changes are made on the host (`openmono config set …`, which the launcher runs
  outside any container; the wrapper runs `openmono config …` in a separate one-shot container) and
  apply when the agent restarts. Git profiles and context thresholds live in the writable
  `preferences.json` instead (see [User preferences](#user-preferences-preferencesjson)), so `/git add`
  and the extension's Git panel keep working in the sandbox. Any other settings write from inside the
  sandbox fails with a message naming the host command. Backends and their keys are read-only there
  too (see [Configuration directory](#configuration-directory-openmono-config)). The rest of
  `~/.openmono` (sessions, memory, artifacts, `preferences.json`) stays writable.
- **Editors and ACP clients** can read this run's trust status with `GET /api/v1/workspace/trust`
  (token required, like every route) and `project_trust` in discovery. The API is read-only: code in
  the container can read the ACP token, so no route grants, changes or revokes trust. An editor grants
  trust by writing the host's store after its own native confirmation, then restarting the agent.
- Until a workspace is trusted, nothing is sent to a project-supplied endpoint: your API key only
  goes to the endpoints in your own settings and backends.

---

### Configuration directory (`~/.openmono-config/`)

The four host-owned files live together in `~/.openmono-config/` (directory `0700`, files `0600`):

| File | Holds |
|---|---|
| `settings.json` | user settings (endpoints, providers, hooks, MCP servers, permissions, gateways) |
| `trusted-workspaces.json` | the workspace trust store |
| `backends.json` | inference backends (no keys) |
| `backend-secrets.json` | backend and gateway keys |

Agent containers mount that directory **read-only as one directory** at
`/home/agent/.openmono-config`. A whole-directory mount matters: host-side writes are atomic
(temp file, then rename), and a single-file bind mount keeps showing the file's old inode, so a
running session would never see the edit. Through the directory mount, running agents pick up
host-side changes to `backends.json` / `backend-secrets.json` (and the `llm.*` settings) at their
next turn, checked by modification time **and** size, so no restart or signal is needed.

The directory sits beside `~/.openmono` rather than inside it because agent containers mount
`~/.openmono` read-write: a directory inside it could be created or filled from a sandbox and then
read by the host. `~/.openmono` itself (sessions, memory, artifacts, `preferences.json`) stays
writable as before.

**Moving the files.** The launcher (`openmono agent`), the wrapper and the host bridge move them
on the host before starting a session; `openmono config migrate --layout` does it on demand. The
first run copies each existing file into the new directory, keeps the originals in
`~/.openmono-config/backups/layout-<UTC timestamp>/`, and creates `settings.json` and
`trusted-workspaces.json` when they did not exist. The old names in `~/.openmono` become relative
symlinks into the new directory, so older tools that read the old paths still see the current
files. Once the directory holds `settings.json`, the old paths are never read; if something
replaces one of the symlinks with a regular file, the next launch sets it aside in
`backups/stray-<UTC timestamp>/` and restores the link. Until the move, everything is read and
written at the old paths, exactly as before. The move refuses to run inside a container.

**Backend changes go through the host.** Inside an agent container (`OPENMONO_SETTINGS_READONLY=1`)
the backend write routes of the ACP API (`POST /api/v1/backends`, including keys,
`DELETE /api/v1/backends/{name}`, `PUT /api/v1/backends/{name}/default`), `openmono config backends`
writes and the TUI's `/models add|edit|remove|gateway` are refused with the exact host command, for
example `openmono config backend add NAME --endpoint URL --key-stdin`. Listing keeps working
(`GET /api/v1/backends`, `/models list`, `config backend list`) and shows only whether a key is
stored. Switching the session's backend with `/models NAME` or the extension's picker keeps
working (the choice is kept in memory and in the session file); `/models default NAME` also tries to
save it as the default for new sessions and, inside the container, prints the host command instead.

```bash
openmono config backend list
openmono config backend add box --endpoint https://box.example.invalid/v1 --model some-model --key-stdin < key.txt
openmono config backend default box
openmono config backend remove box
```

`config backend` is the short form of `config backends` (`default` = `set-default`; `set` and
`set-key` work too). The launcher runs it on the host; the wrapper runs it in its host-side
one-shot container, with the configuration directory mounted writable.

**`backends.json` format.** A JSON object; each key is a backend name, each value an entry:

| Field | Type | Meaning |
|---|---|---|
| `name` | string | the backend name (same as the key) |
| `endpoint` | string | OpenAI-compatible base URL |
| `default_model` | string, optional | model used when none is chosen |
| `provider_type` | string | `openai-compat` (default) |
| `is_local` | bool | a local server (no key prompt) |
| `nickname` | string, optional | display name |
| `context_size` | int, optional | context cap for this backend |
| `web_gateway` | string, optional | per-backend web gateway URL |
| `managed` | string, optional | `local` for the server this machine runs |
| `default` | bool, optional | `true` on the default backend only |

A top-level `"_default_backend": "<name>"` mirrors the default for older readers. No keys appear here.

```json
{
  "box": {
    "name": "box",
    "endpoint": "https://box.example.invalid/v1",
    "default_model": "some-model",
    "provider_type": "openai-compat",
    "is_local": false,
    "default": true
  },
  "local": {
    "name": "local",
    "endpoint": "http://localhost:7474",
    "default_model": "local-model",
    "provider_type": "openai-compat",
    "is_local": true,
    "context_size": 32768,
    "managed": "local"
  },
  "_default_backend": "box"
}
```

**`backend-secrets.json` format.** A flat JSON object of strings, `0600`: `<backend>` is that
backend's model key, `<backend>@web_gateway` its gateway key, `@web_gateway` the global gateway
key. Every write re-reads the file and changes only the named entries.

```json
{
  "@web_gateway": "example-gateway-key",
  "box": "example-model-key",
  "box@web_gateway": "example-box-gateway-key"
}
```

## CLI flags

Flags passed to `openmono agent` override settings.json and env vars for that session only.

| Flag | Equivalent setting | Description |
|------|--------------------|-------------|
| `--config <path>` | — | Load settings from a specific file |
| `--model <name>` | `llm.model` | Override the model name |
| `--endpoint <url>` | `llm.endpoint` | Override the LLM server endpoint |
| `--workdir <path>` | — | Override the working directory for this run |
| `--verbose`, `-v` | — | Show full LLM stream, SSE events, and token counts |
| `--detail` | — | Show extra detail in TUI panels |
| `--tui` | — | Force the TUI renderer |
| `--classic` | — | Use classic scrolling terminal instead of TUI |
| `--no-acp` | — | Disable the ACP server |
| `--trust-workspace` | `OPENMONO_TRUST_WORKSPACE=1` | Apply the project settings that need [workspace trust](#workspace-trust) for this run without asking; nothing is saved |
| `--acp-only` | — | Start in ACP server mode (no TUI) — for VS Code / Cursor extension |
| `--acp-port <port>` | — | ACP server port (default: `7475`). The server binds loopback only and requires `Authorization: Bearer` with this run's token (`acp.token` in the container's token directory, see [SETUP](SETUP.md#vs-code--cursor-extension)) |
| `--git-profile <name>` | `git.default` | Select a git auth profile for this session's commits/pushes (see `git` below) |

---

## `openmono config` commands

Read and write settings.json from the terminal without editing the file directly.

```bash
openmono config set llm.endpoint http://localhost:7474
openmono config set llm.model qwen3.8-27b
openmono config get llm.endpoint
openmono config unset llm.api_key
```

These always write to `~/.openmono/settings.json`. Project-level `.openmono/settings.json` is read when present, but `openmono config` does not write it, and there is no `--global` flag.

`config get`/`list` **redact secrets** — any key path ending in `api_key`, `apikey`,
`token`, or `secret` prints as `(masked)`, in the agent CLI and in the launcher
alike. Writes that touch a secret path flip `settings.json` to `0600` (atomic
temp-file + rename), so a pasted PAT or API key is never left world-readable.

### Passing keys

A key typed as a command argument ends up in your shell history and, while the
command runs, in the process list that every user on the machine can read. Pass
keys from a file or from stdin instead:

```bash
openmono config set llm.api_key --key-stdin                 # prompts; input is not echoed
openmono config set web.gateway_key --key-file ~/gw.key     # first line of the file
openmono config backends add relay --endpoint https://relay.example.com/v1 --key-stdin
openmono config backends set relay --web-gateway-key-file ~/gw.key
openmono config backends set-key relay --key-file ~/relay.key
openssl rand -hex 24 | openmono config set llm.api_key --key-stdin
```

- `--key-file PATH` / `--key-stdin` work for `backends add`, `backends set` and
  `backends set-key`; `--web-gateway-key-file` / `--web-gateway-key-stdin` set a
  backend's gateway key; `config set llm.api_key|web.gateway_key` take both.
- Only the first line is used; a trailing newline/CR and surrounding spaces are
  dropped. An empty key is an error (clear a key with `set-key NAME ""` or
  `config unset`). A key file readable by other users gets a warning — keep it `0600`.
- Only one key per command can come from stdin.
- The launcher hands keys to `jq` through its environment and to `curl` through
  a config on stdin, so they never appear on a child process's command line.
- The inline forms (`--key KEY`, `config set llm.api_key KEY`) still work and
  print a reminder.

---

## Full example

```jsonc
{
  "llm": {
    "endpoint": "http://localhost:7474",
    "model": "qwen3.8-27b",
    "max_output_tokens": 16384,
    "temperature": 0.7,
    "top_p": 0.8,
    "top_k": 20,
    "presence_penalty": 1.5
  },
  "providers": {
    "anthropic": {
      "api_key": "sk-ant-...",
      "model": "claude-opus-4-7",
      "active": false
    },
    "openai": {
      "api_key": "sk-...",
      "model": "gpt-4o",
      "active": false
    },
    "ollama": {
      "endpoint": "http://localhost:11434",
      "model": "llama3",
      "active": false
    }
  },
  "permissions": {
    "tools": {
      "Bash": {
        "allow": ["git *", "dotnet *", "npm *"],
        "deny": ["rm -rf *"],
        "ask": ["sudo *"]
      }
    }
  },
  "hooks": {
    "pre_tool_use": [
      {
        "if": { "tool": "Bash", "input_contains": "rm" },
        "run": "echo '{{tool_name}}: {{tool_input}}' >> audit.log"
      }
    ],
    "post_tool_use": [],
    "session_start": []
  },
  "mcp_servers": {
    "my-server": {
      "command": "npx",
      "args": ["-y", "@my-org/mcp-server"],
      "env": { "MY_KEY": "value" },
      "enabled": true
    }
  },
  "model_presets": {
    "precise": {
      "temperature": 0.2,
      "top_p": 0.9,
      "active": false
    }
  },
  "playbooks": {
    "paths": [".openmono/playbooks/", "~/.openmono/playbooks/"]
  },
  "web": {
    "gateway": "http://localhost:47480",
    "search": true,
    "scrape": true
  },
  "git": {
    "default": "work",
    "profiles": {
      "work": { "type": "ssh", "ssh_key": "~/.ssh/id_ed25519_work", "user": "Jane Dev", "email": "jane@work.dev" },
      "personal": { "type": "https", "host": "github.com", "token_env": "GITHUB_PAT_PERSONAL", "user": "jane-dev", "email": "jane@example.com" }
    }
  },
  "frp": {
    "version": "0.71.1"
  },
  "auto_detect_code_graph": true
}
```

---

## `llm`

Controls the active LLM connection and sampling parameters. At startup, `model` is read from the server's `/props` endpoint and the context size is detected from the server (see [Context window](#context-window-per-session)).

For multiple inference endpoints with runtime switching, see **Backends** in
[`MODELS.md`](MODELS.md#backends-multiple-inference-endpoints) — configured in
`~/.openmono/backends.json`, switched per session with `/models`.

#### One connection model

`backends.json` plus `backend-secrets.json` are the source of truth for every connection.
The **default backend** is the entry flagged `"default": true`; `llm.endpoint`, `llm.model`,
`llm.context_size` and `llm.api_key` are views of it, so `openmono config set llm.endpoint ...`
and `openmono config backends set <default> --endpoint ...` do the same thing. With no backend
yet, the first `config set llm.*` creates one (`local` for a loopback endpoint, else
`relay-<port>`). The name `default` is only an alias for the flagged default; a real entry named
`default` wins.

- `settings.json` keeps non-connection settings, plus a compatibility copy of `llm.endpoint` /
  `llm.model` (and a `default` secret) so older images keep working. It is rewritten only when it differs.
- A backend flagged `"managed": "local"` is the inference server this machine runs. The
  installers and `apply_settings.sh` keep its endpoint (follows `inference.port`), model, context
  cap and key; a relay stays the default and is never rewritten. `openmono config backends
  ensure-managed` does this idempotently; the key is generated once and never rotated by a re-install.
- On agent start (and with `openmono config migrate`) a one-time, idempotent migration folds an
  older layout into this model: it merges or renames the seeded `default` entry (never dropping
  an endpoint), flags the default and the managed local backend, and copies a global
  `llm.context_size` to each backend that has none. Before changing anything it backs up
  `backends.json` and `backend-secrets.json` to `~/.openmono/backups/unified-config-<time>/`
  (0700; names only in `journal.txt`, never key values) and restores them automatically on any
  failure. `config migrate --dry-run` prints the plan; `--rollback` restores the latest backup.
  Where the flagged default and a differing `settings.json` `llm.endpoint` disagreed, the flagged
  default now wins; the journal notes it.
- A project-level `.openmono/settings.json` sets `llm.endpoint`, `web.gateway`, `providers` or
  `model_presets.*.endpoint` only for a trusted workspace (see [Workspace trust](#workspace-trust)).

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `endpoint` | string | `http://localhost:7474` | OpenAI-compatible chat endpoint. This is the default backend's endpoint (`openmono config set llm.endpoint URL` edits that backend in `backends.json`) |
| `model` | string | *(from /props)* | Model name sent in requests (the default backend's `default_model`) |
| `api_key` | string | — | Default backend key. Stored in `backend-secrets.json` (entry `default`, 0600), not in `settings.json`: `openmono config set llm.api_key --key-stdin` (or `--key-file PATH`) writes it there, and a value left in `settings.json` by an older version is moved on the next agent start (a timestamped 0600 backup of `settings.json` is kept, with `llm.api_key` removed once the key is in the secrets file; a different key already in the secrets file is reported and left for you to resolve). The secrets file stays mode 0600 and is not encrypted: the agent container and the shell scripts both read it, and OS keystores are not available the same way on Linux, macOS and inside that container |
| `context_size` | int | *(from the server)* | Explicit context size in tokens (the default backend's `context_size`). Acts as a **cap**: the effective size is `min(server value, context_size)`; used as-is when the server reports nothing. Also `OPENMONO_CONTEXT_SIZE` |
| `max_output_tokens` | int | `16384` | Max tokens per response |
| `temperature` | float | `0.7` | Sampling temperature |
| `top_p` | float | `0.8` | Nucleus sampling threshold |
| `top_k` | int | `20` | Top-K sampling |
| `presence_penalty` | float | `1.5` | Penalise repeated tokens |
| `min_p` | float | `0.0` | Min-P sampling cutoff |
| `repetition_penalty` | float | `1.0` | Repetition penalty multiplier |
| `reasoning_effort` | string | *(unset)* | Starting reasoning effort for new sessions. The session's `/think` toggle and level (`off`, `low`, `medium`, `high`, `xhigh`) override it: `/think off` turns thinking off, and a level picked in the session replaces the configured value. On Muse Glimmer 1.5, `/think off` sends `reasoning_effort: "low"` instead of `"none"`, because its chat template has no off level (`low` is its lowest, strength 8) and falls back to `xhigh` (strength 512) when the effort is dropped. Glimmer setup writes the profile default (`high`, or `medium` on the Ryzen 9 7940HS brick). The RTX 3060 profile sets `low`. Remove the key to use the model profile |

### Context window (per session)

Every session plans against the window of the backend **it** runs on, not a
process-wide number. The size is resolved when the session starts, on every
`/models` backend or model switch, and on resume:

1. The server's own value: `/props` `default_generation_settings.n_ctx`
   (per slot on llama.cpp), `/props` `n_ctx`, the minimum `/slots` `n_ctx`,
   `/health` `max_context` (Strata), then `/v1/models` fields.
2. `llm.context_size` / `OPENMONO_CONTEXT_SIZE` (or an active preset's
   `context_size`) caps that value; with no server value it is used directly
   (source `configured`).
3. A backend's own `context_size` in `~/.openmono/backends.json` is a cap for
   that backend only (and is used directly when its server reports nothing); a
   backend without one is never clamped by a value set for the default backend.
   `llm.context_size` is the default backend's value.
4. Otherwise the size is `unknown` and model calls are refused until one is
   configured. A built-in default is never applied silently.

The startup log names the detected backend kind (`llama.cpp`,
`llama.cpp-fork`, `strata` or `unknown`) next to the size. When a switch or a
resume lands on a smaller window, the history is checkpointed/compacted to fit
before the next request.

### `context`

Thresholds for automatic checkpointing and compaction. All are optional.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `checkpoint_pct` | float (0–1) | `0.85` | Checkpoint (summarize older turns, keep the full history on disk) when the prompt reaches this share of the context window. Env `OPENMONO_CHECKPOINT_PCT` |
| `compact_pct` | float (0–1) | unset | Optional cap: compact the current window no later than this share of the context window. Unset = no percentage cap (see below). Env `OPENMONO_COMPACT_PCT` |
| `image_tokens` | int | `1280` | Tokens counted per attached image when estimating the prompt |

#### Where to set them

| Where | How | Wins over |
|-------|-----|-----------|
| Live change | `/settings context ...` in the TUI or chat, the extension's Settings page, `PUT /api/v1/context-thresholds`; held by the running agent and also written to `preferences.json` | everything below, until the agent restarts |
| Environment | `OPENMONO_CHECKPOINT_PCT=0.9`, `OPENMONO_COMPACT_PCT=0.95` (fractions between 0 and 1) | the files |
| Project file | `<workspace>/.openmono/settings.json` | the user files |
| Preferences file | `~/.openmono/preferences.json` (writable from the sandbox, allowlisted; `$OPENMONO_DATA_DIR/preferences.json` when that is set) | the settings file |
| Settings file | `~/.openmono/settings.json` (read-only inside agent containers; older values move to preferences.json on the host) | the defaults |
| Default | checkpoint 85%, no compaction cap | |

The VS Code settings `openmono.context.checkpointPct` / `compactPct` (percent, empty by default)
are not a layer of their own: the extension pushes a filled-in one to the agent as a live change
whenever it connects and whenever the setting changes, and its Settings page writes both.

#### Changing them while the agent runs

No restart is needed. The agent re-resolves the thresholds at a safe point: at the start of each
turn and before each checkpoint/compaction check of a turn, never inside a summary call. A run in
progress is never interrupted; it switches at its next step. Gauges (the extension's context ring)
show the new trigger points at once, because they read the thresholds as they are now.

- **Files.** The agent checks the modification time of the project `settings.json`, the user
  `preferences.json` and the user `settings.json` (three stat calls) at those points, so editing the file by hand, or `openmono config context set ...`
  from another shell, is picked up without anything else. A hand edit of a key also drops a live
  value for that key, so the later edit is never shadowed.
- **Live change.** `/settings context checkpoint 90`, `/settings context compact none`,
  `/settings context reset` (also `/config ...`), in the TUI and in the chat (ACP) slash commands,
  and the endpoint below. A live change is validated like the CLI (checkpoint 50–95%, cap 50–99%),
  written to `preferences.json` (so it survives a restart) and held in memory, where it outranks an
  environment variable. That is why an `OPENMONO_*_PCT` set in the container does not mask it. A
  reset removes the key from `preferences.json` (and, on the host, from the settings.json fallback)
  and the live value, and the next layer (environment, project file, preferences file, settings
  file, default) applies again. Inside a container a value still in settings.json keeps applying
  until it is removed on the host.
- **After a restart** the live layer is gone: the environment, then the files, apply as written.
  If an environment variable or a project value outranks the saved one, the change reports what a
  restart would use. The VS Code extension no longer passes the thresholds as container environment
  for this reason.

`GET|PUT /api/v1/context-thresholds` (same bearer token and Host/Origin checks as every ACP route;
`?session=<id>` or `"session"` in the body selects the window the trigger tokens are for):

```
PUT {"checkpoint_pct": 90, "compact_pct": null}        # percent (90, "90%") or fraction (0.9); null/"default" resets; {"reset": true} resets both
 -> {"ok": true,
     "checkpoint": {"percent": 90, "source": "live", "source_detail": "...", "min_percent": 50, "max_percent": 95, ...},
     "compact":    {"percent": null, "source": "default", "min_percent": 50, "max_percent": 99, ...},
     "context_window": 65536, "checkpoint_at_tokens": 58982, "compact_at_tokens": 57344,
     "applied": {"checkpoint_at_tokens": 55705, "compact_at_tokens": 57344}, "pending_apply": true,
     "warnings": [...], "precedence": ["live", "env", "project", "user", "default"]}
```

A bad value answers 400 and nothing changes (all fields are checked before any is written). A
checkpoint at or above the cap is accepted with a warning in `warnings`. While a turn streams, the
session also gets a `usage` event with the new `checkpoint_at_tokens` / `compact_at_tokens`.

Example `~/.openmono/preferences.json` (shares are fractions of the window; `settings.json` takes the same shape as a read-only fallback):

```json
{
  "context": {
    "checkpoint_pct": 0.9,
    "compact_pct": 0.95
  }
}
```

From the command line (writes the user file; values are checked: checkpoint 50–95%, compaction cap
50–99%, written as fractions; `90`, `90%` and `0.9` all mean 90%):

```bash
openmono config context                          # effective values, where each comes from, trigger tokens
openmono config context --window 64k             # trigger tokens for a given window (default: the default backend's context_size)
openmono config context set checkpoint 90        # same as: openmono config set context.checkpoint_pct 90
openmono config context set compact 95           # optional cap, same as: openmono config set context.compact_pct 95
openmono config context unset compact            # back to the default (also: checkpoint, all)
```

Inside a running TUI or chat session:

```
/settings context                       # show values, sources and trigger tokens for this session's window
/settings context checkpoint 90         # change live
/settings context compact none          # remove the cap
/settings context reset                 # remove both saved values
```

The launcher's `openmono config` (bash, needs `jq`) has the same `context set|unset` and validation
for `config set context.*_pct`, and `openmono config context` prints the values and where they come
from; the trigger tokens and the project-file layer are shown by the agent's own CLI.

Setting a checkpoint that is not below the compaction cap is allowed but warns: the agent pulls
the checkpoint down to stay just below compaction. `openmono config unset <key>` removes any
dotted key from the user file.

The checkpoint share is of the whole window, the same denominator as the context
gauge, and the prompt it is compared with includes the tool definitions.

Compaction is the backstop and by default has no percentage: it fires at
`context − headroom − tool_buffer`, where `headroom = min(4096, context/2)`
(room for the reply and for the summary call's own output) and
`tool_buffer = min(one maximum inline tool result, context/8)`. One maximum
inline tool result is the 16,000-character artifact threshold, about 4,000
tokens; anything larger is saved as an artifact, so one more tool result can
always land after the trigger. Compaction never fires below half the window.
`max_tokens` on each request is clamped so prompt + output fit the window, so a
larger `llm.max_output_tokens` does not move the triggers. `compact_pct` can
only lower the compaction trigger.

The checkpoint always fires before compaction: if `checkpoint_pct` would land
within a gap of compaction (`max(1024, context/64)` tokens, at most a quarter of
the compaction trigger), it is pulled down to leave that gap. Summarization is
chunked to fit the window, so a checkpoint call at that point always fits.

Defaults (checkpoint / compaction, tokens and share of the window):

| Window | Checkpoint | Compaction |
|--------|-----------|------------|
| 32K  | 23,648 (72.2%)  | 24,672 (75.3%)  |
| 64K  | 55,705 (85.0%)  | 57,440 (87.6%)  |
| 128K | 111,411 (85.0%) | 122,976 (93.8%) |
| 256K | 222,822 (85.0%) | 254,048 (96.9%) |

When the server reports `prompt_tokens`, that number is preferred over the
local estimate.

ACP frontends see the same numbers: usage events carry `context_window`,
`context_source` (`server` | `configured` | `unknown`), `checkpoint_at_tokens`
and `compact_at_tokens`; checkpoint events carry `merged_previous`, compaction
events carry `chunks`; the backend switch response carries `context_window`,
`context_source`, `pending_context_shrink` and `notice`; and
`GET /api/v1/sessions/{id}` reports `context_size` and `context_size_source`.

`--ctx-checkpoints` and `--cache-ram` on llama-server are server-side caches
for prompt reuse; they are unrelated to the agent's checkpoints above.

---

## `providers`

Named provider configurations. Set `"active": true` on one to use it as the active provider. The provider is selected at startup; `/model` only changes the model name sent to it.

```jsonc
"providers": {
  "anthropic": { "api_key": "sk-ant-...", "model": "claude-opus-4-7", "active": true },
  "openai":    { "api_key": "sk-...",     "model": "gpt-4o",           "active": false },
  "ollama":    { "endpoint": "http://localhost:11434", "model": "llama3", "active": false }
}
```

| Key | Type | Description |
|-----|------|-------------|
| `api_key` | string | Provider API key |
| `endpoint` | string | Override the default endpoint URL |
| `model` | string | Model name for this provider |
| `active` | bool | Set to `true` to activate this provider |

Only one provider can be active at a time. The built-in `local` provider uses `llm.endpoint` directly.

---

## `permissions`

Per-tool allow/deny/ask rules. Rules are glob patterns matched against the tool's input string. Evaluated after the built-in capability check.

```jsonc
"permissions": {
  "tools": {
    "Bash": {
      "allow": ["git *", "dotnet *"],
      "deny":  ["rm -rf *"],
      "ask":   ["sudo *"]
    },
    "FileWrite": {
      "deny": ["*.env", "*.pem"]
    }
  }
}
```

| List | Behaviour |
|------|-----------|
| `allow` | Auto-approve without prompting |
| `deny` | Reject and show a denial warning to the user |
| `ask` | Always prompt, even if a session-level allow is set |

Permissions from user and project settings are merged additively. A project's `allow` rules apply
only in a trusted workspace; its `deny` and `ask` rules always apply (see [Workspace trust](#workspace-trust)).

---

## `hooks`

Shell commands triggered at key points in the agent loop. Templates `{{tool_name}}` and `{{tool_input}}` are available in `run`. Timeout: 30 s.

```jsonc
"hooks": {
  "pre_tool_use": [
    {
      "if": { "tool": "Bash", "input_contains": "rm" },
      "run": "echo '{{tool_name}}: {{tool_input}}' >> audit.log"
    }
  ],
  "post_tool_use": [],
  "session_start": [
    { "run": "echo 'Session started' >> session.log" }
  ]
}
```

| Hook | When |
|------|------|
| `session_start` | Once, when the agent session initialises |
| `pre_tool_use` | Before each tool call |
| `post_tool_use` | After each tool call completes |

The `if` condition is optional. Both `tool` (exact name) and `input_contains` (substring) can be combined.

Hooks from user and project settings are merged additively. Project hooks run only in a trusted
workspace (see [Workspace trust](#workspace-trust)).

---

## `mcp_servers`

MCP servers connected on session init. Each server's tools are registered as `mcp__{serverName}__{toolName}`. A server is either **stdio** (OpenMono launches a subprocess and talks JSON-RPC over its stdin/stdout) or **remote** (OpenMono connects to an HTTP endpoint). Set `command` for a stdio server or `url` for a remote one; a server needs exactly one of the two.

### stdio servers

```jsonc
"mcp_servers": {
  "my-server": {
    "command": "npx",
    "args": ["-y", "@my-org/mcp-server"],
    "env": { "API_KEY": "..." },
    "working_directory": "/path/to/dir",
    "enabled": true
  }
}
```

| Key | Required | Description |
|-----|----------|-------------|
| `command` | for stdio | Executable to run |
| `args` | no | Arguments array |
| `env` | no | Extra environment variables |
| `working_directory` | no | Working directory for the subprocess |
| `enabled` | no | Set to `false` to disable without removing (default: `true`) |

### Remote servers (HTTP)

A server with a `url` is reached over the network instead of being spawned. The default transport is **streamable HTTP** (what current MCP servers use). Set `"transport": "sse"` only for older servers that still use the deprecated HTTP+SSE transport (protocol `2024-11-05`, the server announces a message endpoint over an event stream).

```jsonc
"mcp_servers": {
  "merofoundry": {
    "url": "https://platform.example.com/mcp",
    "oauth": true
  },
  "internal-api": {
    "url": "https://internal.example.com/mcp",
    "token_env": "INTERNAL_MCP_TOKEN",
    "timeout": 60
  }
}
```

| Key | Required | Description |
|-----|----------|-------------|
| `url` | for remote | Absolute `http(s)` endpoint of the server |
| `transport` | no | `"http"` (streamable HTTP, the default) or `"sse"` (legacy HTTP+SSE) |
| `oauth` | no | `true` runs the OAuth 2.1 sign-in described below (default: `false`) |
| `bearer_token` | no | Static bearer token. Prefer `token_env` so the token stays out of settings files |
| `token_env` | no | Name of an env variable holding a bearer token; wins over `bearer_token` when both are set |
| `headers` | no | Extra request headers sent to the server (object of name/value pairs) |
| `timeout` | no | Per-request timeout in seconds (default: `30`). `0` or less waits indefinitely |
| `enabled` | no | Set to `false` to disable without removing (default: `true`) |

**OAuth (`"oauth": true`)**: on first connect OpenMono discovers the server's OAuth endpoints (`/.well-known/oauth-authorization-server` and the RFC 9728 protected-resource metadata), registers itself as a native client (no client secret, RFC 7591), opens a browser window for you to sign in, and captures the redirect on a loopback port. The resulting access and refresh tokens are cached in `~/.openmono/mcp-oauth/<server>/token.json` (owner-read/write only) and renewed automatically; delete that directory to sign in again. This is the flow used by OAuth-protected MCP servers such as MeroFoundry.

A remote server in a **project** settings file is a held field like a stdio server: it is not connected until you trust the workspace, and the trust prompt shows where it would send traffic.

**Auto-detected servers**: `code-review-graph` is registered automatically if found in PATH with a graph DB present — no config needed.

---

## `model_presets`

Named LLM parameter bundles. Activate one via `"active": true` or the `OPENMONO_MODEL_PRESET` env var. Activation is applied at startup; there is no runtime command to switch presets. The built-in `qwen` and `qwen38` presets ship with the default sampling values for their model families. The built-in `qwen4` preset is the 4 Dec 2026 bench: temperature 1.0, top_p 0.95, top_k 20, presence_penalty 0, max_output_tokens 16384, one concurrent request. Qwen4 does not send `reasoning_effort`. Activate it with `OPENMONO_MODEL_PRESET=qwen4`. A Qwen4 install also writes those values on `llm`.

```jsonc
"model_presets": {
  "precise": {
    "temperature": 0.2,
    "top_p": 0.95,
    "top_k": 40,
    "active": false
  },
  "creative": {
    "temperature": 1.0,
    "top_p": 0.9,
    "active": false
  }
}
```

Presets support all fields from [`llm`](#llm). Only one preset can be active at a time. A preset changes only what it names: without `endpoint` or `context_size` the `llm` values stay as they are; a preset `context_size` is explicit, so it caps the server value like `llm.context_size`.

---

## `playbooks`

```jsonc
"playbooks": {
  "paths": [".openmono/playbooks/", "~/.openmono/playbooks/"]
}
```

Additional directories to scan for `.yaml` playbook files. Paths are checked in order; all discovered playbooks are registered.

---

## `web`

Controls the self-hosted web search and scraping gateway. Services are auto-detected via `GET /services` on the gateway — no manual config needed if you used `openmono setup search` or `openmono setup scraper`.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `gateway` | string | *(same as `llm.endpoint`)* | Caddy gateway base URL (`:47480`) |
| `search` | bool | *(auto-detected)* | Force-enable/disable SearXNG routing for `WebSearch` |
| `scrape` | bool | *(auto-detected)* | Force-enable/disable Scrapling routing for `WebFetch` |
| `endpoint_as_gateway` | bool | `true` | When `gateway` is unset, try `llm.endpoint` as the gateway (the bundled stack serves the model and the web services behind one proxy). Set `false` to use the direct providers instead. |

Override via env vars: `OPENMONO_WEB_SEARCH=1` / `OPENMONO_WEB_SCRAPE=1` (truthy: `1/true/yes/on`).

### Gateway routing and keys

`WebSearch` and `WebFetch` resolve the gateway on every call from the session's **active backend**, so sessions on different backends route independently:

1. The backend's own `web_gateway` (set per entry in `backends.json`, or through the ACP backends API / extension). Its key is the backend's gateway key, or the backend's model key when no separate gateway key is stored.
2. The global `web.gateway`, with the global gateway key. Without one, the default backend key (`llm.api_key`) is sent, as in earlier versions.
3. `llm.endpoint`, only when `web.gateway` is unset and `endpoint_as_gateway` is not `false` (logged once).
4. The direct providers (DuckDuckGo, Mojeek, Brave, plain HTTP fetch).

Inside the agent container a `localhost`/`127.0.0.1` gateway URL is sent to the Docker host (`host.docker.internal`), the same as loopback LLM endpoints; the stored value is left as written. A route that rejects the request (for example `401`) falls through to the next one. Capabilities (`GET /services`) are probed once per gateway URL and cached; a probe that found nothing is retried after a minute.

Gateway keys never go into `settings.json` or `backends.json`. They are stored in `backend-secrets.json` (0600): `<backend>@web_gateway` for a backend's gateway and `@web_gateway` for the global one. Set the global key with `openmono config set web.gateway_key --key-stdin` (or `--key-file PATH`); set a backend's with `POST /api/v1/backends` (`web_gateway`, `web_gateway_key`). `GET /api/v1/backends` returns the URL and `has_web_gateway_key`, never the key.

Every way of creating or editing a backend takes the same two fields, validates the URL the same way (absolute `http(s)`; `none` or empty clears it) and stores the key only in `backend-secrets.json`:

| Path | URL | Key |
|---|---|---|
| `openmono config backends add NAME --endpoint URL` | `--web-gateway URL` | `--web-gateway-key-file PATH`, `--web-gateway-key-stdin` (or `--web-gateway-key KEY`) |
| `openmono config backends set NAME` | `--web-gateway URL\|none` | `--web-gateway-key-file PATH`, `--web-gateway-key-stdin` (or `--web-gateway-key KEY`; `""` clears) |
| ACP `POST /api/v1/backends` / VS Code extension | `web_gateway` | `web_gateway_key` (write-only) |
| TUI `/models add` / `/models edit NAME` (wizards), `/models add NAME URL --web-gateway=URL` | prompted / as shown | masked prompt; saved to `backend-secrets.json` on confirm |
| TUI `/models gateway NAME URL\|none` | as shown | masked prompt; saved to backends.json / backend-secrets.json (saved backends only) |

`openmono config backends list`, `/models list` and `GET /api/v1/backends` show the gateway URL and whether a gateway key is stored, never the key. `openmono config backends remove NAME` also deletes `NAME@web_gateway`. A running agent picks up these edits on its next web tool call (it re-reads `backends.json` / `backend-secrets.json` when their modification time changed).

→ [Web services architecture](ARCHITECTURE.md#inference-side-web-services-caddy-gateway)

---

## `git`

Named git auth profiles for the agent's commits and pushes. A session uses its own saved selection if it made one (via `/git <name>` or `/git off`, which is persisted with the session and restored on resume), otherwise `--git-profile`/`OPENMONO_GIT_PROFILE` if given, otherwise `git.default`, otherwise the host's own credentials are passed through (legacy behaviour). The profile applies per session to every git command the session runs. Create a new profile interactively with `/git add` (a wizard that walks you through SSH-key or PAT setup and writes the section for you) instead of hand-editing JSON. Profiles and `git.default` are stored in `~/.openmono/preferences.json` (writable from the sandbox, allowlisted); the same section in `settings.json` still works as a read-only fallback and is moved to preferences.json on the host. See **[GIT-AUTH.md](GIT-AUTH.md)** for the full reference, PAT scoping, hot-swap, resume behaviour, and troubleshooting.

```jsonc
{
  "default": "work",
  "profiles": {
    "work": { "type": "ssh", "ssh_key": "~/.ssh/id_ed25519_work", "user": "Jane Dev", "email": "jane@work.dev" },
    "personal": { "type": "https", "host": "github.com", "token_env": "GITHUB_PAT_PERSONAL", "user": "jane-dev", "email": "jane@example.com" }
  }
}
```

---

## Host bridge (`openmono agent --host`)

The bare-metal host sub-agent has its **own** config file: `~/.openmono/host-bridge.json`
(0600, never holds secrets). It is *not* part of `settings.json`. `openmono config`
routes `host.*` keys to that file; every other key still goes to `settings.json`.

### Running the daemon

The host-bridge daemon is the bare-metal executor. Run it directly, or let
`openmono agent --host` start/stop it around an agent session:

```bash
openmono host daemon     # start the daemon (preferred; it stays up after the agent exits)
openmono host status     # is it running? shows version + paired-session count
openmono host stop       # stop it
```

Then pair any sandbox agent to it with `/host on` inside the agent (`/host off`
revokes it mid-session). The daemon listens on `127.0.0.1:7476` plus — on Linux —
the docker bridge gateway (`docker0`/`br-*`) so the agent container reaches it
via `host.docker.internal`; on macOS Docker Desktop forwards that name to the
host loopback natively. It never binds `0.0.0.0` or any LAN interface. The pair
secret stays host-side: compose, `docker/openmono-wrapper.sh` and the VS Code
extension all mount `/dev/null` over `~/.openmono/host-bridge.json` in the agent
container, so a sandbox pairs through a launcher invite or an approved pair
request (`openmono host requests` / `openmono host approve <session>`; the
extension approves the session you turned host on for).

### Policy keys

```bash
openmono config set host.sudo_policy allow      # escalation policy
openmono config set host.exec_default ask       # default policy for host commands
openmono config set host.run_as myuser           # account host commands run as
openmono config set host.allow_list "git *,docker *,systemctl status *"
openmono config set host.deny_list "rm *,dd *,mkfs *"
openmono config set host.timeout_ms 600000      # foreground command timeout
openmono config get host.sudo_policy
openmono config unset host.run_as
```

### Key → JSON path mapping

| `openmono config` key | JSON path in `host-bridge.json` | Type | Default |
|-----------------------|--------------------------------|------|---------|
| `host.exec_default` | `.host_exec.default` | `ask` \| `allow` \| `deny` | `ask` |
| `host.sudo_policy` | `.allow_sudo` | `ask` \| `allow` \| `deny` | `ask` |
| `host.run_as` | `.run_as` | username (empty = whoever runs the bridge) | *(empty)* |
| `host.allow_list` | `.host_exec.allow` | string array (comma-separated on the CLI) | `git *`, `systemctl status *`, `journalctl *` (Linux; macOS samples ship `git *`, `launchctl list *`, `log show *`) |
| `host.deny_list` | `.host_exec.deny` | string array (comma-separated on the CLI) | *(sample deny list)* |
| `host.timeout_ms` | `.timeout_ms` | integer (milliseconds) | `300000` |

Policy semantics (`ask`/`allow`/`deny`) are shared between both policy keys:
`ask` prompts y/N per command (or per escalation, for `host.sudo_policy`); a **yes
is in-memory only for that one command and is never persisted**. Non-interactive
runs fail closed (an `ask` that cannot be confirmed is denied). See
[Deployment modes — host sub-agent](DEPLOYMENT-MODES.md#run-as-identity-sudo-and-the-paper-trail)
for the full behavior.

Install-time presets (non-interactive): `OPENMONO_HOST_BRIDGE`, `OPENMONO_HOST_EXEC_DEFAULT`,
`OPENMONO_HOST_SUDO`, `OPENMONO_HOST_RUN_AS`, `OPENMONO_HOST_PASSWORD_FILE`.

---

## `acp_server`

The ACP server is configured mostly through CLI flags (see above). One key is read from the user-level settings file (`~/.openmono/settings.json`); a project's `.openmono/settings.json` cannot set it.

```json
{
  "acp_server": {
    "allowed_hosts": ["oma_agent1"]
  }
}
```

| Key | Default | Description |
|-----|---------|-------------|
| `allowed_hosts` | `[]` | Extra `Host` header names the server accepts besides loopback, for example a container name another container uses to reach the agent. Exact host names only (letters, digits, `.`, `-`, `_`), matched case-insensitively. Wildcards, ports and schemes are rejected with a warning. Merged with `OPENMONO_ACP_ALLOWED_HOSTS`. The port in the `Host` header must still be one the server answers on |

Request rules (see [SECURITY.md](SECURITY.md#acp-server-access-control) for why):

- Every request needs `Authorization: Bearer <token>` with this container's token (`~/.local/state/openmono/acp/port-<port>/acp.token` on the host; new on every start).
- POST needs `Content-Type: application/json`, even with no body (send `{}`).
- PUT, PATCH and DELETE need `Content-Type: application/json` only when they carry a body.
- The token protects against other local users, web pages and the network. It does not protect against code running inside the agent's own container, which can read the token.

---

## Top-level controls

These are resolved from CLI flags or environment variables. The current config loader does not apply their `settings.json` equivalents, except `auto_detect_code_graph`, where only `true` is honored.

| Control | Source | Default | Description |
|---------|--------|---------|-------------|
| `auto_detect_code_graph` | settings.json | `true` | Auto-register MCP graph servers if found. A `false` value is currently ignored |
| `verbose` | `--verbose` | `false` | Log full LLM stream and tool pipeline |
| `show_detail` | `--detail` | `false` | Show extra detail in TUI panels |
| `data_directory` | `OPENMONO_DATA_DIR` | `~/.openmono` | Where sessions, memory, and checkpoints are stored |
| `working_directory` | `--workdir` / `OPENMONO_WORKSPACE` | cwd | Override the workspace root |
| `host_working_directory` | `OPENMONO_HOST_WORKSPACE` | — | Host path when running inside Docker (used for bind-mount mapping) |

---

## `logging`

### `logging.tool_results`

Every tool call leaves a record for operators; none of it is ever sent to the
model. The agent log gets an `[OMA_TOOLCALL] id=… tool=… args_bytes=…` line and
a matching `[OMA_TOOLRESULT] id=… tool=… class=… exit=… duration_ms=… bytes=…
sha256=… artifact=… preview="…"` line (paired by call id). With `full_output`
on, the whole output is written to
`<data_directory>/artifacts/<session>/tool-log/<call id>.txt`. Secrets are
masked before anything is written; `bytes`/`sha256` describe the original output.
Playbooks with `log_output` also write a failed or aborted step's transcript
(assistant text, tool calls, result previews) before the error.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `enabled` | bool | `true` | Write the lines and files at all |
| `preview_bytes` | int | `2048` | Max bytes of the redacted preview in the result line |
| `full_output` | bool | `true` | Write the redacted full output file |
| `max_bytes_per_call` | int | `10485760` | Larger outputs keep head and tail with a marker |
| `max_bytes_per_session` | int | `52428800` | After this, no more files (`artifact=capped`) |

---

## Environment variables

All env vars override their settings.json equivalents regardless of load order.
`OPENMONO_CONTEXT_SIZE`, like `llm.context_size`, caps the server-reported
context size (`min(server, explicit)`) and is used as-is when the server reports
none.

| Variable | Equivalent setting |
|----------|--------------------|
| `OPENMONO_ENDPOINT` | `llm.endpoint` |
| `OPENMONO_MODEL` | `llm.model` |
| `OPENMONO_API_KEY` | `llm.api_key` |
| `OPENMONO_CONTEXT_SIZE` | `llm.context_size` |
| `OPENMONO_MAX_OUTPUT_TOKENS` | `llm.max_output_tokens` |
| `OPENMONO_TOP_P` | `llm.top_p` |
| `OPENMONO_TOP_K` | `llm.top_k` |
| `OPENMONO_PRESENCE_PENALTY` | `llm.presence_penalty` |
| `OPENMONO_MIN_P` | `llm.min_p` |
| `OPENMONO_REPETITION_PENALTY` | `llm.repetition_penalty` |
| `OPENMONO_REASONING_EFFORT` | `llm.reasoning_effort` |
| `OPENMONO_WORKSPACE` | `working_directory` |
| `OPENMONO_HOST_WORKSPACE` | `host_working_directory` |
| `OPENMONO_DATA_DIR` | `data_directory` |
| `OPENMONO_MODEL_PRESET` | Activate a preset by name |
| `OPENMONO_PROVIDER` | Activate a provider by name |
| `OPENMONO_VISION_ENABLED` | `inference.vision_enabled` — set to `1` to enable image input (the settings file wins when explicitly set) |
| `OPENMONO_WEB_SEARCH` | `web.search` — set to `1` to force-enable SearXNG routing |
| `OPENMONO_WEB_SCRAPE` | `web.scrape` — set to `1` to force-enable Scrapling routing |
| `OPENMONO_GIT_PROFILE` | `git.default` — the per-session git auth profile selection (never written to settings.json) |
| `OPENMONO_TOOL_LOG` | `logging.tool_results.enabled` (`0`/`1`/`true`/`false`) |
| `OPENMONO_TOOL_LOG_PREVIEW_BYTES` | `logging.tool_results.preview_bytes` |
| `OPENMONO_TOOL_LOG_FULL_OUTPUT` | `logging.tool_results.full_output` |
| `OPENMONO_TOOL_LOG_MAX_BYTES_PER_SESSION` | `logging.tool_results.max_bytes_per_session` |
| `OPENMONO_TOOL_LOG_MAX_BYTES_PER_CALL` | `logging.tool_results.max_bytes_per_call` |
| `OPENMONO_ACP_ALLOWED_HOSTS` | `acp_server.allowed_hosts` — comma-separated; merged with the settings list |
| `OPENMONO_ACP_TOKEN_DIR` | Directory (not the token) where this run writes `acp.token`; launchers point it at the container's own mount `/run/openmono/acp`. `OPENMONO_ACP_TOKEN` is retired and ignored (with a warning) |
| `OPENMONO_IN_CONTAINER` | Set to `1` to run the ACP container port relay when `/.dockerenv` and `/run/.containerenv` are both absent |
