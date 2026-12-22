# Strata backend (Linux)

## Qwen4-35B-A3B (recommended)

OpenMonoAgent.ai uses Strata v0.2.29 (Control and engine strata-q4-lite 0.1.77) for Unsloth Qwen4-35B-A3B when a row in `scripts/qwen4-profiles.json` matches. Install detects GPU name and VRAM (`nvidia-smi`), GPU count, compute capability, system RAM, AVX2/FMA/F16C, the driver CUDA version, and disk speed, prints the profile and why, and writes `~/.openmono/qwen4-server.json` plus the tested client settings. Override with `openmono setup --qwen4-profile=ID`.

Which row a box gets, with its quant, context and draft-layer depth, is listed in [MODELS.md](MODELS.md#qwen4-rows-in-detail). In short:

- 8 GB cards from 28 GiB of RAM, 12-19 GB cards from 12 GiB, and 24 GB-class cards (including 32 GB cards) at any RAM.
- Single 48, 64 and 80 GB+ cards, two 32 GB cards, and a CPU without AVX2.
- The RTX 3060 12 GB only at 12-27 GiB; otherwise it gets Inkling 2 Mini.
- Every Strata row uses the draft layer (MTP): depth 4 on the 24 GB rows from 28 GiB, the larger cards, two 32 GB cards and the no-AVX2 CPU; depth 3 on the 8 GB, 12 GB and under-28 GiB 24 GB rows.
- The Radeon 780M rows run on llama.cpp (Vulkan), not Strata.

### Test notes

Tested rows are one 24 GB-class GPU with 64 GB-class RAM, one 24 GB-class GPU with 32-48 GB-class RAM (`24gb-ram32`: the 64 GB block with the draft layer (MTP) on at spec 4, plus `--resident-budget-gib` from reported RAM, 16 across 28-55 GiB; measured under a cgroup memory cap of 28 GiB at 30K prefill about 5090 tok/s, with decode at 30K 204 tok/s with MTP on against 144 with it off (code 252 against 155) for about 46 MiB more VRAM and no more RAM, while the engine's automatic budget gave 509 / 95 at 28 GiB and failed to load at 24 or 20 GiB), one 12 GB-class GPU with 16 GB-class RAM, one 8 GB-class GPU with 32 GB-class RAM, and two 32 GB-class GPUs (2x V100). The Radeon 780M Qwen4 rows (`7940hs-vulkan-iq4` and `7940hs-vulkan`) are opt-in and run on llama.cpp with Vulkan, not Strata. The December 2026 default on a Ryzen 9 7940HS brick with 32 GB RAM is Muse Glimmer 1.5 30B; see [MODELS.md](MODELS.md) and [WHICH-MODEL.md](WHICH-MODEL.md). The 12 GB row (`12gb-ram16`) was tested 4 to 5 Dec 2026 on an RTX 3060 12 GB with 16 GB RAM and no AVX2: UD-IQ4_XS, server context 32768, client context 24576, max output 6144, int8 KV, `--ple-io mmap`, `--vram-reserve-mib 64`, `--expert-cache auto` (about 4748 slots, 7.5 GiB; the full arena is not locked), MTP on (the q4_0 drafter runtime; the engine flag value is `--mtp-q4 all`), spec 4, spec-min-p 0.35, prefill auto. An 8 hour build passed 46/46 hidden checks and 73/73 agent tests, decode about 30 tok/s, peak 54 C. No AVX2 builds Strata from source at the pinned tag (v0.2.29 today; v0.2.26 at the time of that test) with `-DSTRATA_GEOMETRY=q4_lite -DSTRATA_ISA_FLOOR=avx -DSTRATA_NATIVE_EXPERTS=ON -DSTRATA_Q6K_EXPERTS=ON`. A 12 GB box with AVX2 uses the shipped cuda12 or cuda13 binary. The installer (`scripts/qwen4.sh prepare`) downloads the shards to `<repo>/models`, builds the engine when needed (`cmake -S strata-src/engine` with CUDA on, Release, tests off, the GPU's arch such as `86-real`, `--target strata`), then runs Strata's own `setup.sh --gguf-dir <repo>/models --mtp on` (`--mtp off` for a row whose `mtp_mode` is off; Strata 0.2.28 and later otherwise skip the draft layer for files already on disk) to make the trunk view, pack, expert profile and MTP runtime and write the server config. `qwen4.sh serve` starts Strata's control server (`terminal/serve/server.py`) with that config; vram reserve and spec stay as Strata's setup measured them. On 4 Dec 2026 the 2x V100 box (sm_70, cuda12 package) scored SWE-style 10/10 in 442 s against Flash-Next at about 1773 s, short decode 150 tok/s against 76, 16K prefill 3175 tok/s, 4 concurrent requests at 115 tok/s aggregate, GSM8K 98/100, and needles to about 240K tokens. That row is UD-IQ4_XS, context 262144, int8 KV, MTP spec 4, spec-min-p 0.35, prefill 512, reasoning budget 256, and one slot via `--batch`. Strata splits the model with `--layer-split auto` (`layer_split` in the run config). Volta and Turing cards, including V100 (sm_70), use the cuda12 package. More than two GPUs, or a driver that cannot run that package, uses llama.cpp tensor split and the install says so. Other larger rows are marked `untested, estimated`. Dec 7 2026 retest (Strata 0.2.28, engine 0.1.76, OMA 1.10.1 qwen4 a722f35, Unsloth Dec 7 files, Dec 7 MTP drafter at Qwen revision e45bb9529f2e): `24gb-ram64` (RTX 3090 Ti, 64 GB RAM) and `2x32gb` (2x V100S) now run UD-Q4_K_XL with spec 4, ple-io ram, int8 KV, context 262144; the 3090 Ti row uses expert cache auto and prefill 8192, the V100 row prefill 512 with layer split auto and no `--batch` or reasoning budget. `8gb-ram32` (RTX 3070) runs UD-IQ4_XS with spec 3 (spec 4 fails to load on 8 GB), ple-io direct, `--mmap-experts`, context 65536, resident budget 18 GiB, and the estimated 8 GB rows use spec 3 too. `12gb-ram16` (RTX 3060) runs UD-IQ4_XS with spec 3 and, for MTP, a drafter built with q4_0 experts (547 MiB instead of 931 MiB, which gives back expert cache slots and about 17% decode after 4K). apply-config writes `qwen4_mtp_spec` from the row.

Strata 0.2.29 (8 Dec 2026, engine 0.1.77, source of the v0.2.29 tag): its setup now builds the Qwen4 draft layer itself at the pinned Dec 7 Qwen revision with every tensor hash checked, so `qwen4.sh mtp-drafter` does nothing for q8_0 experts and only builds the q4_0 drafter for a row with `mtp_experts` q4_0 (`12gb-ram16`). Matched benchmarks on the 8 GB and 12 GB test boxes (HumanEval 20, GSM8K 20, 50 tool calls, 10 minute soak), 0.2.28 MTP against 0.2.29 MTP: RTX 3070 decode 85 / 89 tok/s short, 66 / 68 code, 67 / 76 after 4K, prefill 4K 1673 / 1784; RTX 3060 decode 36 / 44 short, 16 / 17 code, 18 / 17 after 4K, prefill 4K 160 / 176; HumanEval, GSM8K and tool calls in the same range and no soak errors. Every row uses MTP.

## Qwen3.8-Flash-Next

On Linux, OpenMono runs inference through **[Strata](https://github.com/Niko1221/Strata)**
instead of the legacy bundled llama.cpp Docker path. Strata serves the
**Qwen3.8-Flash-Next** model through an OpenAI-compatible API at
`http://127.0.0.1:7474/v1` (plus `/v1/messages` for Anthropic-style clients and
`/v1/responses`). The .NET agent talks to it exactly like any other
OpenAI-compatible provider — any API key and any model name work.

OpenMono does **not** vendor Strata: `scripts/strata.sh` clones upstream Strata
(default `~/strata`) and drives its documented Linux flow (`./setup.sh`). Model
weights (~70 GB, resumable download) live in Strata's own data dir.

> **Credits / license.** Strata is MIT-licensed by Niko1221 and contributors;
> the model is [Qwen3.8-Flash-Next](https://huggingface.co/Qwen/Qwen3.8-Flash-Next)
> by the Qwen team (compressed by ISTA-DASLab, UkisAI, Unsloth), and Strata
> builds on [llama.cpp / ggml](https://github.com/ggml-org/llama.cpp). See
> Strata's `LICENSE` and `docs/HOW_IT_WORKS.md` after cloning. Nothing below
> changes Strata's own licensing.

## Requirements

Strata runs on the host, not in Docker. OpenMono installs it on this box:

| | |
|---|---|
| **GPU** | NVIDIA RTX 20/30/40/50 or AMD RX 7900/7800/7700/9060/9070 (XT), AI PRO R9700, RX 6800/6900. **12 GB+ VRAM** |
| **RAM** | 48 GB-class box (about 44 GiB or more of system RAM). Weights are about 70 GB and stream from disk. (Qwen4 on Strata has its own RAM ladder — see [MODELS.md](MODELS.md) — and does not need a 48 GB-class box.) |
| **Disk** | About 80 GB free. An SSD is preferred. |
| **OS** | Linux. Ubuntu and Ubuntu derivatives (tested on Ubuntu 24.04 LTS), with a current NVIDIA driver. CUDA 13 is installed during setup. |

OpenMono offers Strata on this box. Setup auto-picks it when the NVIDIA card has 24 GB or more of VRAM. On a smaller NVIDIA card with the same RAM, it is in the `openmono setup --options` menu.

## Single-box install (agent + Strata on one machine)

```bash
openmono setup            # picks Strata on a qualifying NVIDIA box
```

What that does (roles `full` / `inference`):

1. `scripts/strata.sh install` — clones Strata, runs `./setup.sh --no-start`
   (`--yes` is passed unless you used `--options` on a TTY, so the default route
   takes Strata's recommended size for the box instead of asking). Re-run to
   resume an interrupted download.
2. Skips the legacy GGUF download, `llama-server` image build, and override —
   there is no `llama-server` container on this backend.
3. `scripts/strata.sh start` — launches Strata's `run-<model>.sh` detached and
   waits for `/health`. First boot loads 35–55 GB into RAM; the PC may feel
   slow for 1–3 minutes. That is normal — don't kill it.
4. Writes `INFERENCE_BACKEND=strata` + `INFERENCE_PORT=7474` to `docker/.env` and
   `~/.openmono/settings.json` gets `llm.endpoint = http://localhost:7474`.

Daily commands are unchanged — they detect the backend from `docker/.env`:

| Command | Strata behavior |
|---|---|
| `openmono start` / `stop` / `restart` | start/stop/restart the host Strata server |
| `openmono logs` | tail Strata's server log (`scripts/strata.sh logs --tail N`) |
| `openmono status` | Strata `/health` + `/v1/models`, gateway containers, GPU |
| `openmono agent` | auto-starts Strata when the local endpoint is down |

Manual equivalents: `bash scripts/strata.sh {check,install,start,stop,status,logs,update}`.
`scripts/strata.sh update` pulls upstream Strata + runs `./update.sh` (no start).

### Single source of truth: `~/.openmono/settings.json`

Port, API key, parallel slots, context, and vision are runtime settings. Edit
them once in `~/.openmono/settings.json` (or with `openmono config set`), then
restart; `openmono start` / `restart` run `scripts/apply_settings.sh --apply`,
which materializes only those shared knobs into the files each backend reads:

- `docker/.env` — `INFERENCE_PORT`, `INFERENCE_PARALLEL`, `LLAMA_API_KEY`,
  Caddy's `LLAMA_UPSTREAM`
- `~/.openmono/strata.env` — `INFERENCE_PORT`, `INFERENCE_PARALLEL`, context
- the generated `~/strata/strata-*.json` + `run-*.sh` — port, parallel, API key

Those files are **applied state**; don't hand-edit them. Install details
(`STRATA_DIR`, family, model, data dir) stay in `strata.env` and are never
copied into settings.json.

```bash
openmono stop                                  # stop with the old applied state
openmono config set inference.port 7474
openmono config set inference.parallel_slots 2
openssl rand -hex 24 | openmono config set llm.api_key --key-stdin
openmono start                                 # apply + start
```

### Bind address and API key

Strata binds `127.0.0.1` only, so nothing on the local network can reach it. On
Linux the agent runs in a container, and `host.docker.internal` there is the
docker bridge address, not loopback, so `strata.sh` also starts a small relay
(`scripts/lib/tcp-forward.py`) that listens on that bridge address and forwards
to Strata (`strata.sh bridge-start|bridge-stop`; `STRATA_BRIDGE_HOST=off`
disables it). To serve other machines, set `STRATA_HOST=<address>` (a key is
then required: `strata.sh` refuses to start without one). Strata's run config
(`strata-*.json`) holds the key, so it is rewritten atomically and kept mode
0600; the key is never passed on a command line, and host-side probes send it
to curl on stdin (`curl -K -`). Every OpenMono
inference server runs with a bearer key — llama.cpp and the gateway read it
from `docker/.llama-api-key` (0600, mounted as a compose secret, never a
container env var), Strata reads `api_key` from its run config — so the key is
not optional on any backend. After upgrading, restart
Strata once (`openmono restart`) so it rebinds to loopback. `apply_settings.sh` creates one on the
managed local backend (`backend-secrets.json`) when it is missing, and the install and every `openmono start`
run that apply — so an install made before this existed repairs itself on the
next `openmono restart`. An existing key is never rotated.

Only `/health` and `/v1/health` are public. Everything else needs the bearer:
`/v1/chat/completions`, `/props`, `/v1/models`, and on Strata also `/slots`
and `/status`.

`openmono status` shows desired vs applied values. To check without changing
anything: `bash scripts/apply_settings.sh --check` (exit 2 = drift).
Parallel slots are asked during install only **with `--options`**; otherwise the
default is 1 (`openmono config set inference.parallel_slots N` changes it later).

Strata's slots are **not** a share of the context. `"parallel": N` is the
engine's `--batch`/`--slots`: the configured context stays whole and **every
slot keeps its own full-context K/V session**. What a slot costs is the VRAM it
takes away from the model's expert cache — about 0.56 GiB at a 32K context with
8-bit KV, more at longer contexts unless KV streaming (`--kv-resident`) keeps
only the attention window resident and puts the rest in pinned RAM. So raising
slots does not shrink anyone's context; it trades per-request speed for
concurrency. Strata serves **2..8 slots** (8 per group with a layer split) and
never refuses a larger number — it logs the count it can actually run
(`batch_slots=N`, also visible as `concurrency.serving` in `GET /v1/status`).
The agent reads the per-slot context from `/health` `max_context` (or `/props`
`n_ctx`) and identifies the backend as `strata`; because slots are not a share
of the context, that number is the full window for every session.
On a lone 12 or 16 GB card upstream recommends staying at 1: a batch costs about
10-25% speed per request there, because different conversations route to
different experts and the expert cache shrinks.

### Switching backends

```bash
OPENMONO_INFERENCE_BACKEND=llama openmono setup   # legacy llama.cpp Docker path
OPENMONO_INFERENCE_BACKEND=strata openmono setup  # Strata (default on Linux)
```

Extra flags after `strata.sh install` are forwarded to Strata's `setup.sh`
verbatim, e.g. `bash scripts/strata.sh install --yes --family coder`. Model,
context, vision, port, and data dir can also be preset:

```bash
STRATA_FAMILY=qwen STRATA_MODEL=IQ2_XS STRATA_VISION=yes INFERENCE_PORT=7474 \
  bash scripts/strata.sh install
```

> **Vision (image input).** Vision is **on by default**. The installer only
> **prompts** — `yes` (GPU projector), `cpu` (CPU-encoded, saves VRAM), or `no` —
> when you ran setup with `--options` on a TTY. Otherwise, and always in
> non-interactive runs, it takes `yes` and logs the choice; preset
> `STRATA_VISION=no` to opt out without `--options`. Whatever you choose is recorded
> in `~/.openmono/strata.env` and mirrored
> to `inference.vision_enabled` in `~/.openmono/settings.json`, so the agent
> knows to accept image parts. Change it later with
> `STRATA_VISION=yes bash scripts/strata.sh install` (the ~70 GB base weights are
> already cached — only the ~900 MB projector is fetched), or flip just the
> agent-side gate with `openmono config set inference.vision_enabled true`.

## Agent configuration

Single-box (`docs/config-examples/strata-single-box.settings.json`):

```bash
openmono config set llm.endpoint http://localhost:7474
openmono config set llm.model Qwen3.8-Flash-Next
# The key: Strata requires one. The installer (and every `openmono start`) creates
# it once on the managed local backend, in ~/.openmono/backend-secrets.json (0600),
# never in settings.json, and never rotates it.
```

`config set llm.*` edits the default backend in `~/.openmono/backends.json`
(see [CONFIG.md](CONFIG.md#one-connection-model)).

Thinking levels: the agent's `off / low / medium / high` knob maps to Strata's
`reasoning_effort` directly (the client's `xhigh` is clamped to `high`, which
is Strata's documented max for Qwen3.8-Flash-Next). `off` is fastest; `high` is best for hard
questions. The legacy `chat_template_kwargs` payload is still sent alongside
for llama.cpp compatibility — each backend reads what it understands.

The RTX 3060 12GB profile is a different Strata: the **0.2.22 terminal**
(`strata launch`) serving Inkling 2 Mini SQ-10, not this Qwen clone. Inkling's
template rejects `high`. That profile sets `llm.reasoning_effort` to `low`, and
an Inkling model name is not sent `high`. See [SETUP.md](SETUP.md#rtx-3060-12gb).
Other GPUs still use the clone described above.

## Dual-box (agent laptop + Strata GPU box via relay)

The **frpc relay path is unchanged** — frpc still tunnels one local port to
`relay.openmonoagent.ai`, and the Caddy gateway still fans that port out to
inference + search + scrape. Only the tunnel *target* is backend-aware:

**Inference box (Strata):**

```bash
openmono setup --inference   # installs Strata, no agent
openmono start               # start Strata
# Optional but recommended: front Strata with the Caddy gateway so the single
# relay port also serves search/scrape:
openmono setup gateway
openmono tunnel setup        # tunnels the gateway, else Strata's port directly
```

`scripts/setup-tunnel-inference.sh` picks the local port automatically:
gateway port when the gateway is installed, otherwise `INFERENCE_PORT` (7474).
When tunneling Strata *directly* (no gateway), the agent-box `llm.api_key` must
be the Strata server's own `--api-key` (set at Strata setup time) — the printed
`LLAMA_API_KEY` guards the Caddy gateway path. `openmono tunnel rotate-key`
rotates the gateway key and restarts Caddy on this backend.

**Agent box:**

```bash
openmono setup --agent
openmono config set llm.endpoint http://<relay-host>:<remotePort>
openmono config set llm.api_key --key-stdin   # paste the key from the inference box
openmono agent
```

The relayed endpoint needs no `/v1` suffix conventions beyond what the
inference box exposes: gateway target → same relay URL serves `/v1/*`,
`/search`, `/scrape`; direct-Strata target → relay URL is Strata itself, so set
`llm.endpoint` to `http://<relay-host>:<remotePort>/v1`.

## Agent-host (bare-metal sub-agent)

Unaffected. The host bridge (`OpenMono.HostBridge`) spawns the same `agent`
container; its endpoint mapping now understands Strata-style endpoints:
a loopback endpoint carrying the `/v1` base path (e.g.
`http://localhost:7474/v1`) is rewritten to `host.docker.internal` with port
and path preserved, while plain `:7474`-style endpoints keep the legacy
`llama-server:7474` mapping. No bridge config changes needed.

## Troubleshooting

| Symptom | Fix |
|---|---|
| `openmono start` says Strata isn't installed | `bash scripts/strata.sh install` (see log + `docs/STRATA.md` requirements) |
| Port 7474 already in use | Strata is already running — check `curl 127.0.0.1:7474/health`, or choose another port with `openmono config set inference.port 7475` then `openmono restart` |
| Very slow / "engine stopped unexpectedly" | Not enough free RAM: close programs or install a smaller size (`strata.sh install --yes --family qwen --model Q2_0`) |
| Download/install interrupted | Re-run the same command — Strata resumes |
| `prompt exceeds the context` | Re-run setup with a bigger context (`bash scripts/strata.sh install --yes --context N`) |
| Agent connects but auth fails through the relay | Direct-Strata tunnel needs Strata's own `--api-key`; gateway tunnel needs `LLAMA_API_KEY` |
| Server starts then dies; `openmono logs` ends with "a non-loopback bind requires an inference API key" | Strata refused a non-loopback bind because no key was set. `openmono restart` repairs it; by hand: `openssl rand -hex 24 | openmono config set llm.api_key --key-stdin && openmono restart` |
| `MapEndpoint` sends the container to the wrong host | Only loopback `/v1*` endpoints map to `host.docker.internal`; relay URLs pass through untouched |

Strata engine detail lives in `~/strata/strata-*.log`; the wrapper log is
`~/.openmono/strata-server.log`.

## What still needs a real GPU box to verify

- [ ] End-to-end `openmono setup` (Strata path) on a qualifying NVIDIA box (48 GB-class RAM), including the ~70 GB model download.
- [ ] `openmono agent` chat + tool calls against Strata (SSE streaming, `reasoning_effort` mapping, `/v1/models` catalog).
- [ ] Dual-box: frpc tunnel → Strata (direct + via Caddy gateway with `docker-compose.strata.yml`), agent box over the relay.
- [ ] `openmono setup gateway/search/scraper` layering on top of a live Strata backend.
- [ ] AMD GPU path (Strata compiles its HIP engine on first install, about 10 to 20 min).
