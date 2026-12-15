<div align="center">
  <img src="docs/assets/logo.png" alt="OpenMonoAgent" width="480" />
</div>

<div align="center">
  <strong>Open-source coding agent. Local-first. Zero cost. Zero cloud.</strong><br/>
  <sub>Built to democratize AI. Powered by .NET.</sub>
</div>

<br>

<div align="center">
  <a href="#quickstart">Quickstart</a> · <a href="#free-course--get-started-with-oma">Free OMA Course</a> · <a href="#whats-shipping">What's shipping</a> · <a href="#how-it-compares">How it compares</a> · <a href="#whats-inside">What's inside</a> · <a href="#agent-host-whole-machine-mode">Agent Host</a> · <a href="#supported-hardware">Hardware</a> · <a href="#pick-your-model">Models</a> · <a href="#docs">Docs</a> · <a href="docs/ROADMAP.md">Roadmap</a> · <a href="#contributing">Contributing</a>
</div>

<br>

<div align="center">
  <img src="https://img.shields.io/badge/status-beta-FF8C00?style=for-the-badge&labelColor=555555" alt="Status: Beta" />
  <a href="https://www.youtube.com/playlist?list=PLJ7vIYQ-dfw4">
    <img src="https://img.shields.io/badge/FREE%20COURSE-OMA%20%7C%20YouTube-FF0000?style=for-the-badge&labelColor=555555" alt="Free OMA Course on YouTube" />
  </a>
  <a href="docs/MODELS.md#why-qwen38-gpu--qwen36-cpu">
    <img src="https://img.shields.io/badge/🚀_now_running-Qwen4--35B--A3B-A3FF66?style=for-the-badge&labelColor=555555" alt="Now running Qwen4-35B-A3B" />
  </a>
</div>

<br>

<div align="center">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10" />
  <img src="https://img.shields.io/badge/license-AGPL--3.0-green" alt="GNU AGPL-3.0 License" />
  <img src="https://img.shields.io/badge/docker-ready-2496ED?logo=docker&logoColor=white" alt="Docker" />
  <img src="https://img.shields.io/badge/llama.cpp-local%20inference-black?logo=llama&logoColor=white" alt="llama.cpp" />
  <img src="https://img.shields.io/badge/self--hosted-yes-brightgreen" alt="Self-hosted" />
  <img src="https://img.shields.io/badge/platform-Linux-FCC624?logo=linux&logoColor=black" alt="Linux" />
  <img src="https://img.shields.io/badge/platform-macOS-000000?logo=apple&logoColor=white" alt="macOS" />
</div>

---

OpenMono is a coding agent that runs **entirely on your hardware**. No subscriptions, no data leaving your network, no per-token billing. It pairs a .NET 10 CLI with its own llama.cpp inference server, giving you a full agentic loop with **21 built-in tools**, Docker sandboxing, and deep code intelligence. NVIDIA GPU, AMD APU (Ryzen 9 7940HS / Radeon 780M iGPU, unified memory), CPU, or Apple Silicon (Metal). **It auto-configures itself**. You own the model, the compute, and the data.

---

<!--  ── FREE OMA COURSE ─────────────────────────────────────── -->
## Free Course — Get Started with OMA

<div align="center">
  <a href="https://www.youtube.com/playlist?list=PLJ7vIYQ-dfw4">
    <img src="docs/assets/free-course-banner.svg" alt="A FREE COURSE on how to get up and running with OMA — build your site, build your web-game, publish it live on the web. Click to watch the full playlist on YouTube." width="800" />
  </a>
  <br/>
  <sub><a href="https://openmonoagent.ai/contact">Need help? Contact us — we'll help you get set up.</a></sub>
</div>

---

## Quickstart

One command. Auto-detects an NVIDIA GPU, the AMD Ryzen 9 7940HS iGPU (Radeon 780M), CPU, or Apple Silicon. Installs model, runtime, and Docker containers.

```bash
bash <(curl -fsSL https://raw.githubusercontent.com/StartupHakk/OpenMonoAgent.ai/refs/heads/main/get-openmono.sh)
```

Then from any project:

```bash
openmono agent            # TUI mode (default)
openmono agent --classic  # classic scrolling terminal
```

<sub><a href="docs/SETUP.md">→ Full command reference</a>. Daily commands, setup flags, GPU/iGPU options · <a href="https://openmonoagent.ai/contact">Need help? Book a call</a></sub>

<br/>

<div align="center">
  <img src="docs/assets/tui-snapshot-openmono.png" alt="OpenMono TUI" width="780" />
</div>

---

<!--  ── WHAT'S SHIPPING ─────────────────────────────────────── -->
## What's shipping

<div align="center">
  <img src="docs/assets/whats-shipping.svg" alt="What's shipping — Web Search & Scraping, Vision, Mobile App, VS Code & Cursor Extension" width="800" />
</div>

<sub><strong>Get them:</strong> <code>openmono setup search</code> · <code>OPENMONO_VISION_ENABLED=1</code> · <a href="https://apps.apple.com/us/app/openmono-ai-coding-agent/id6766077801">App Store</a> · <a href="https://play.google.com/store/apps/details?id=ai.openmonoagent.app&hl=en_US">Google Play</a> · <a href="https://marketplace.visualstudio.com/items?itemName=StartupHakk.openmono-agent">VS Code Marketplace</a></sub>

---

<!--  ── HOW IT COMPARES ─────────────────────────────────────── -->
## How it compares

Most coding agents are cloud products wearing an open-source label. Your prompts, your code, and your context hit someone else's servers on every keystroke. OpenMono runs the model on your hardware — after the one-time setup, **inference costs nothing**. Your code never leaves the machine. No account. No usage dashboard. No API key.

<div align="center">
  <a href="docs/ARCHITECTURE.md"><img src="docs/assets/table-compare.svg" alt="How OpenMono compares to Claude Code and OpenCode across cost, privacy, inference, sandboxing, code intelligence, extensibility, MCP, UI, and hardware" width="800" /></a>
</div>


→ [Full architecture + diagram](docs/ARCHITECTURE.md) · [5 provider backends](docs/MODELS.md) · runs at **~280 to 374 tok/s on a 24 GB GPU**, ~33 tok/s code on the Radeon 780M

---

## What's inside

<table>
<tr>
<td width="50%" valign="top">

<strong style="color:#A3FF66;">01</strong> · **Bundled inference — zero config, zero cost**  
llama.cpp ships inside Docker. Installer detects your hardware and picks the right model. After setup, every token is free.

`GPU` Qwen4-35B-A3B UD-Q4_K_XL on Strata 0.2.29 · ~280 to 374 tok/s decode on a 24 GB card with 64 GB RAM  
`iGPU` Qwen4-35B-A3B UD-IQ4_XS · Radeon 780M from 28 GiB · ~33 tok/s code  
`Mac` Qwen3.6-35B-A3B UD-Q4_K_XL · Metal, 48 GB+ · ~45 to 48 tok/s

→ [Models & reasoning mode](docs/MODELS.md)

</td>
<td width="50%" valign="top">

<strong style="color:#A3FF66;">02</strong> · **Agentic loop that earns its name**  
Up to 1,000 iterations per turn. Doom-loop detection nudges on repeated tool batches, escalates the nudge at 3 consecutive detections, and ends the turn at 5. Checkpoints at 65% context fill, compacts at 80%. Runs until done — then stops.

</td>
</tr>
<tr>
<td valign="top">

<strong style="color:#A3FF66;">03</strong> · **[21 tools](docs/ARCHITECTURE.md), guarded pipeline**  
Every call: parse → schema validate → path sanity → plan-mode gate → host-mode gate → permission check → cache → pre-hook → execute → post-hook → artifact store → cache write → invalidate. Read-only tools run in parallel. Nothing bypasses the pipeline.

</td>
<td valign="top">

<strong style="color:#A3FF66;">04</strong> · **5 specialist sub-agents**  
Isolated sessions with locked tool sets and turn budgets:

`Explore` · read-only discovery · 100 turns  
`Plan` · architecture, no writes · 100 turns  
`Coder` · full file access · 300 turns  
`Verify` · adversarial + Roslyn · 150 turns  
`general-purpose` · everything · 200 turns

</td>
</tr>
<tr>
<td valign="top">

<strong style="color:#A3FF66;">05</strong> · **Docker sandbox**  
In sandbox mode the project mounts as `/workspace`. The agent reads and writes your real files. That mount is the blast radius; nothing outside it is visible. [Agent Host](#agent-host-whole-machine-mode) is the explicit exception: machine-level actions run only through approved `HostExec` calls.

</td>
<td valign="top">

<strong style="color:#A3FF66;">06</strong> · **Deep code intelligence**  
Roslyn: type hierarchy, blast-radius, cross-file symbol search, callers, diagnostics — 5-min compilation cache. LSP for TypeScript, Python, Go, Rust, lazy-started on first use.

Auto-detects [graphify](docs/graphify.md) (semantic concept graph, 25+ languages) and [code-review-graph](docs/code-review-graph.md) (structural call graph via MCP, ~22 tools) if installed — no config needed.

</td>
</tr>
<tr>
<td valign="top">

<strong style="color:#A3FF66;">07</strong> · **[Playbooks](docs/PLAYBOOKS.md)**  
YAML workflows with typed parameters, conditional gates, and checkpoint/resume.

</td>
<td valign="top">

<strong style="color:#A3FF66;">08</strong> · **[5 provider backends](docs/MODELS.md)**  
Local llama.cpp is the default; Strata is the supported Linux high-end backend. OpenAI, Anthropic, and Ollama are available but WIP — see [Models](docs/MODELS.md) for details. Providers are selected in `settings.json` at startup; `/model` switches the model on the active provider.

</td>
</tr>
<tr>
<td valign="top">

<strong style="color:#A3FF66;">09</strong> · **Distributed inference**  
Agent on your laptop, inference on a separate GPU machine. No port forwarding — tunnel is established outbound from the inference box. Free relay at [app.openmonoagent.ai](https://app.openmonoagent.ai).

→ [Dual-box setup guide](docs/SETUP.md#dual-box-setup)

</td>
<td valign="top">

<strong style="color:#A3FF66;">10</strong> · **Vision**  
Attach images in chat with `@screenshot.png` or ask the agent to read any image file. The multimodal projector (mmproj) is downloaded automatically at setup. Supported formats: PNG, JPG, GIF, WebP. Large images are auto-resized to fit within the image budget. Enable vision in `settings.json` (`inference.vision_enabled`) or set `OPENMONO_VISION_ENABLED=1`.

→ [Vision setup & usage](docs/SETUP.md#vision)

</td>
</tr>
<tr>
<td valign="top">

<strong style="color:#A3FF66;">11</strong> · **Private web search & scraping**  
Self-hosted search via SearXNG — your queries never leave the machine. Anti-bot scraping via Scrapling + Camoufox (real browser, Cloudflare bypass). Single Caddy gateway, auto-detected. Falls back to DuckDuckGo / direct fetch when the gateway is absent.

`openmono setup search` · `openmono setup scraper`

→ [Web services architecture](docs/ARCHITECTURE.md#inference-side-web-services-caddy-gateway)

</td>
<td valign="top">

<strong style="color:#A3FF66;">12</strong> · **VS Code extension**  
The full agent loop in your editor sidebar — streaming responses, live Markdown, file edits, bash, and permission prompts without leaving VS Code. Connects to the local agent over ACP on port `7475`. The server binds to loopback and requires a bearer token that each container generates on start and shares only through its own token directory. Also works in Cursor.

`code --install-extension StartupHakk.openmono-agent`

→ [Extension docs](docs/SETUP.md#vs-code--cursor-extension) · [Marketplace](https://marketplace.visualstudio.com/items?itemName=StartupHakk.openmono-agent)

</td>
</tr>
</table>

<div align="center">
  <img src="docs/assets/dual-box-server.png" alt="Distributed inference: agent on laptop, inference on GPU machine" width="680" />
</div>

---

<!--  ── AGENT HOST ──────────────────────────────────────────── -->
## Agent Host (whole-machine mode)

HostExec is a first-class tool, backed by a host-bridge daemon that runs the command on the machine. It is opt-in. `openmono setup` offers it, and the default is No, because it breaks the container sandbox's isolation by design. Add it later with `bash scripts/install-host-bridge.sh`. Non-interactive:

```bash
OPENMONO_HOST_BRIDGE=1 OPENMONO_HOST_EXEC_DEFAULT=ask openmono setup --agent
```

Drop `--agent` for the full role. Set `OPENMONO_HOST_EXEC_DEFAULT=allow` to skip the per-command prompt. The deny list, sudo policy, and audit log still apply.

`openmono upgrade` updates the checkout and rebuilds the agent image. `openmono upgrade --check` previews and does not apply. When a release changes the default model for your hardware, `openmono upgrade` asks before it downloads or switches anything (`--switch-model` says yes without asking). `openmono agent --host` starts the daemon, then the agent. Manage it with `openmono host daemon`, `status`, `stop`, `requests`, `approve <id>`, `deny <id>`, and `invite`. Inside the agent: `/host status`, `/host on`, `/host off`.

HostExec is available only while the session is paired. Parameters: `command`, `timeout_ms` (default 300000, max 600000), `background`, `as_root`. The default permission is Ask. The HostExec permission card is Allow, Allow all, Deny, or Deny all. A HOST EXECUTION card accepts allow once, allow all for this session, allow 30 minutes, allow today, deny, and deny all. A blanket allow never covers root. `host.sudo_policy` defaults to ask. The daemon that `openmono agent --host` starts has no one to prompt, so an ask policy fails closed: `as_root` runs only when `host.sudo_policy` is allow. The operator bridge prompts for each escalation when the policy is ask.

Settings live in `~/.openmono/host-bridge.json` (mode 0600): `host.exec_default` (ask, allow, or deny; default ask), `host.sudo_policy` (ask, allow, or deny; default ask), `host.run_as`, `host.allow_list`, `host.deny_list` (checked first), `host.timeout_ms`. Every command is audited under `~/.openmono/logs/`.

The daemon binds `127.0.0.1:7476` (`OPENMONO_HOST_DAEMON_PORT` overrides) plus the Docker bridge IP on Linux, and the vmnet bridge on macOS for Colima or Lima. It never binds `0.0.0.0`. Pair with the pair secret, a launcher invite, or an approval request you accept with `openmono host approve`. Invites are TTL-bounded, not single-use (default 900 seconds, range 30 seconds to 86,400 seconds). An idle pairing token expires after 2 hours.

Stand up a server, trace a crash from system logs, or install and configure software. You decide per call how far it reaches.

→ [Host bridge settings](docs/CONFIG.md#host-bridge-openmono-agent---host)

---

<!--  ── SUPPORTED HARDWARE ──────────────────────────────────── -->
## Supported Hardware

<div align="center">
  <img src="docs/assets/table-hardware-linux.svg" alt="Linux. NVIDIA GPU and AMD iGPU (Ryzen 9 7940HS / Radeon 780M): the auto-selected model, context size, and speed for each VRAM and RAM configuration" width="800" />
</div>

<br/>

<div align="center">
  <img src="docs/assets/table-hardware-macos.svg" alt="macOS, Apple Silicon (Metal): the auto-selected model, context size, and speed for each unified-memory size" width="800" />
</div>

<sub>Setup detects the GPU, iGPU and system RAM and picks the model without asking. On Linux the default is Qwen4-35B-A3B when a Qwen4 row matches: an 8 GB card from 28 GiB of RAM, a 12-19 GB card from 12 GiB, a 24 GB-class card at any RAM, single 48, 64 and 80 GB+ cards, two 32 GB cards, a CPU without AVX2, and the Radeon 780M iGPU from 28 GiB. The RTX 3060 12 GB gets Qwen4 at 12-27 GiB and Inkling 2 Mini otherwise. Every row, with its quant, context and fallback, is in <a href="docs/MODELS.md#qwen4-rows-in-detail">docs/MODELS.md</a>. Pass <code>--options</code> to choose yourself, or <code>--model=&lt;name&gt;</code> to pin a model (see <a href="#pick-your-model">Pick your model</a>). Linux setup is tested on Ubuntu 24.04 LTS. macOS needs Apple Silicon (M1+) and macOS 14+; 48 GB+ is the tested size, and Intel Macs run agent-only.</sub>

### Benchmarks

Auto-selected model for each tier setup actually installs. RAM is reported GiB (a 32 GB box reports about 30). tok/s is decode. `not benched` means the profiles and the docs have no measured figure for that row. Cards with 20 to 23 GB of VRAM use the 24 GB Qwen4 rows. Their llama.cpp fallback, if Qwen4 cannot run, is the 16 GB model.

| Hardware | Memory | Model | Accuracy | tok/s |
|---|---|---|---|---|
| Ryzen 9 7940HS / Radeon 780M, iGPU mode | 28 GiB+ | Qwen4-35B-A3B UD-IQ4_XS | IQ4_XS | ~22 to 34 |
| Ryzen 9 7940HS / Radeon 780M, iGPU mode | under 28 GiB | Ternary-Bonsai-2-27B PQ2_0 | ternary PQ2_0 | ~17 to 20 |
| Ryzen 9 7940HS, CPU mode | DDR5-5600 dual-channel | Qwen3.6-35B-A3B UD-Q4_K_XL | standard | ~20 |
| Apple M5 Pro (48 GB+ Apple Silicon), recommended | 64 GB unified (tier is 48 GB+) | Qwen3.6-35B-A3B UD-Q4_K_XL | standard | ~45 to 48 |
| Apple Silicon | 24 to 47 GB unified | Ternary-Bonsai-2-27B PQ2_0 | ternary PQ2_0 | not benched |
| Apple Silicon | 16 to 23 GB unified | Ternary-Bonsai-2-27B PTQ1_0 | ternary PTQ1_0 | ~8 to 10 |
| NVIDIA 8 GB | 28 to 55 GiB RAM | Qwen4-35B-A3B UD-IQ4_XS | IQ4_XS | ~68 to 89 |
| NVIDIA 8 GB | 56 GiB+ RAM | Qwen4-35B-A3B UD-IQ4_XS | IQ4_XS | not benched |
| NVIDIA 8 GB | under 28 GiB RAM | Qwen3.6-35B-A3B UD-Q4_K_XL | standard | not benched |
| NVIDIA 12 to 19 GB, not an RTX 3060 (RTX 4070, RTX 4060 Ti 16 GB, RTX 4080) | 12 to 27 GiB RAM | Qwen4-35B-A3B UD-IQ4_XS | IQ4_XS | not separately benched |
| NVIDIA 12 to 19 GB, not an RTX 3060 | 28 GiB+ RAM | Qwen4-35B-A3B UD-IQ4_XS | IQ4_XS | not benched |
| RTX 3060 12 GB | 12 to 27 GiB RAM | Qwen4-35B-A3B UD-IQ4_XS | IQ4_XS | ~17 to 44 |
| RTX 3060 12 GB | under 12 GiB, or 28 GiB+ | Inkling 2 Mini SQ-10 | SQ-10 | ~66 short, ~13 at 64K |
| NVIDIA 24 GB (RTX 3090, RTX 4090), recommended | 56 to 79 GiB RAM | Qwen4-35B-A3B UD-Q4_K_XL | Q4_K_XL | ~280 to 374 |
| NVIDIA 24 GB (RTX 3090, RTX 4090) | 28 to 55 GiB RAM | Qwen4-35B-A3B UD-Q4_K_XL | Q4_K_XL | ~204 to 252 |
| NVIDIA 24 GB | under 28 GiB, or 80 GiB+ | Qwen4-35B-A3B UD-IQ4_XS | IQ4_XS | not benched |
| NVIDIA 32 GB (includes RTX 5090) | 28 to 79 GiB RAM | Qwen4-35B-A3B UD-Q4_K_XL | Q4_K_XL | not separately benched |
| NVIDIA 32 GB (includes RTX 5090) | under 28 GiB, or 80 GiB+ | Qwen4-35B-A3B UD-IQ4_XS | IQ4_XS | not benched |
| NVIDIA 48 GB, one card | any RAM | Qwen4-35B-A3B UD-Q4_K_XL | Q4_K_XL | not benched |
| NVIDIA 64 GB, one card | any RAM | Qwen4-35B-A3B UD-Q6_K | Q6_K | not benched |
| NVIDIA 80 GB+, one card | any RAM | Qwen4-35B-A3B Q8_0 | Q8_0 | not benched |
| Two 32 GB GPUs | any RAM | Qwen4-35B-A3B UD-Q4_K_XL | Q4_K_XL | ~190 to 232 |
| CPU with AVX2, no GPU | about 20 GB+ RAM | Qwen3.6-35B-A3B UD-Q4_K_XL | standard | ~17 to 20 |
| CPU without AVX2 | any RAM | Qwen4-35B-A3B UD-IQ4_XS | IQ4_XS | not benched |
| NVIDIA 24 GB+, Qwen4 cannot run | any RAM | Qwen3.8-27B UD-Q4_K_M | full | ~45 to 70 (RTX 3090), ~70 to 100 (RTX 4090) |
| NVIDIA 16 GB, Qwen4 cannot run | any RAM | Qwen3.8-27B UD-IQ3_XXS | lower | ~20 to 42 |
| NVIDIA 12 GB, Qwen4 cannot run | under 12 GiB RAM | Ternary-Bonsai-2-27B PQ2_0 | ternary PQ2_0 | ~28 to 32 |
| Opt-in `--model=flash-next` | 24 GB+ VRAM, 48 GB-class RAM | Qwen3.8-Flash-Next | IQ3_S on the measured boxes | ~86 to 101 code |

The Accuracy column is the quant `scripts/qwen4-profiles.json` selects, or the `accuracy` field in `scripts/models.json` (`full`, `standard`, `lower`, `bonsai-pq2`, `bonsai-ptq1`). Qwen4 does not set a full-accuracy flag. `full` is only the llama.cpp fallback on 24 GB+, Qwen3.8-27B UD-Q4_K_M, and that file is still a Q4 quant. The 24 GB speeds were measured on an RTX 3090 Ti. An RTX 4090 takes the same row and has no separate bench. The 56 to 79 GiB pair is short and code prompts (about 250 tok/s after 32K on that row). The 28 to 55 GiB pair is at 30K context. The ~17 to 44 figure is the RTX 3060 at 12 to 27 GiB. Other 12 to 19 GB cards share that profile and were not benched on their own. Inkling ~66 is a 512-token prompt on the 32 GB RAM box. That profile starts at 64K, where the same box measured ~13. The ~8 to 10 Mac figure was measured at 32k context on a 16 GB M4 mini. The shipped preset on that tier is 16k.

### Pick your model

By default, setup picks a model for the hardware and does not ask. On a terminal, `openmono setup --options` shows a menu of what this machine can run. The default answer is 1, the hardware pick (Qwen4 when a profile matches, otherwise Qwen on stock llama.cpp). Pin one with `--model=qwen4|qwen|bonsai-pq2|bonsai-ptq1|flash-next`. Shorthands: `--qwen4`, `--qwen`, `--bonsai`, `--bonsai-ptq1`, `--flash-next`. Force a Qwen4 row with `--qwen4-profile=ID`.

**Qwen4-35B-A3B** is the recommended local model. See [Qwen4-35B-A3B](#qwen4-35b-a3b). **Qwen** is stock llama.cpp, including CPU mode (about 20 GB RAM). **Bonsai 2 27B** is a ternary build on the PrismML llama.cpp fork (PQ2_0 about 7.2 GB, PTQ1_0 about 5.9 GB). On Linux it runs on an NVIDIA GPU, or on the AMD Ryzen 9 7940HS iGPU (Radeon 780M) through the Prism Vulkan image. There is no CPU image. It is the auto-pick on a 12 GB NVIDIA card only when no Qwen4 row matches (under 12 GiB of RAM, a slow disk, or a driver older than CUDA 12), which is where the llama.cpp Qwen tier would otherwise drop to a 9B. On the 780M it is the auto-pick under 28 GiB. From 28 GiB that iGPU gets Qwen4 UD-IQ4_XS. **Qwen3.8-Flash-Next** runs on Strata: Linux, an NVIDIA GPU, and a 48 GB-class box (about 44 GiB or more of system RAM), with weights streamed from disk. It is opt-in only (`--model=flash-next`). Setup never auto-picks it.

Linux context presets, before the vision trim: Bonsai 196,608 on 24 GB, 131,072 on 16 GB, 98,304 on 12 GB, 32,768 on 8 GB. Qwen 196,608 on 24 GB and 180,224 on 16 GB. On a 24 GB card the two match. Bonsai's benefit is fitting a 27B model in less VRAM, not a longer window. Vision is on by default and trims the 24 GB preset to 172,032 for both (a 16 GB card goes to 98,304 for both).

### Qwen4-35B-A3B

OpenMonoAgent.ai recommends Unsloth Qwen4-35B-A3B (UD-Q4_K_XL on the 24 GB rows at 28-79 GiB and the 2x 32 GB row, UD-IQ4_XS on the other 24 GB rows and the 8 GB and 12 GB rows) served by [Strata](https://github.com/Niko1221/Strata) v0.2.29 (engine strata-q4-lite 0.1.77). Setup detects the GPU, VRAM, GPU count, system RAM, CPU flags (AVX2, FMA, F16C), driver CUDA version, and disk speed, then writes the matching row from `scripts/qwen4-profiles.json`. The client settings from the 4 Dec 2026 bench are `max_output_tokens` 16384, temperature 1.0, top_p 0.95, top_k 20, presence_penalty 0, one slot, and `reasoning_effort` omitted. Pass `--qwen4-profile=ID` to force a row, or `--qwen4-profile=llama` to stay on llama.cpp.

Task scores below are the v1.9.0 run (commit e4b8eae). Decode speeds are the 8 Dec 2026 retest on Strata 0.2.29, from the matching row in `scripts/qwen4-profiles.json`.

| Box | Result |
|---|---|
| 24 GB GPU, 64 GB RAM (RTX 3090 Ti) | SWE-style suite 8/10 in 797 s (v1.9.0). Decode 374 short / 280 code tok/s, prefill about 5200 tok/s at 4K (8 Dec 2026). Needles 40/40 up to 233K tokens. 1 hour of hard load, 0 errors. |
| 8 GB GPU, 32 GB RAM (RTX 3070) | 4/4 tasks in 109 s (v1.9.0). Decode 89 short / 68 code tok/s, prefill about 1780 tok/s at 4K (8 Dec 2026). |
| 2x 32 GB GPU (V100, sm_70), Strata cuda12 | SWE-style suite 10/10 in 442 s (v1.9.0). Decode 232 short / 190 code tok/s (Flash-Next 101 code on the same 8 Dec run). 16K prefill about 3260 tok/s. 4 concurrent requests 115 tok/s aggregate. GSM8K 98/100. Needles to about 240K tokens. |
| 12 GB GPU, 16 GB RAM (RTX 3060, no AVX2) | 8 hour accountant app build: 46/46 hidden checks by hour 6, agent tests 73/73, decode about 30 tok/s during that run, peak GPU 54 C, no crashes. Later matched bench: 44 short / 17 code tok/s. Tasks on this box are prefill and SSD bound. |

On the 8 Dec 2026 head to head, Qwen3.8-Flash-Next at IQ3_S tied Qwen4 on coding and decoded slower: about 86 tok/s code on the 24 GB row against 280, and about 101 tok/s code on 2x 32 GB against 190. Qwen4 is the recommended default. Flash-Next stays available with `--model=flash-next`, and `--model=qwen` stays on llama.cpp.

Tiers use VRAM and RAM thresholds, not GPU names; the one exception is the RTX 3060 12 GB, which the 12 GB rows above 27 GiB exclude so it keeps its Inkling profile. A 24 GB-class card gets a row at any RAM size: at 28-55 GiB it keeps UD-Q4_K_XL at 262K with an explicit 16 GiB resident budget and the draft layer on at spec 4 (tested under a 28 GiB memory cap: decode at 30K 204 tok/s, 144 with the draft layer off; 30K prefill about 5090 tok/s), and under 28 GiB it uses UD-IQ4_XS at 131072 context with a smaller resident budget. At 56-79 GiB it keeps UD-Q4_K_XL at 262K. At 80 GiB and up (96, 128 and 256 GB-class boxes) it uses UD-IQ4_XS at 262K with a larger expert cache. A single card with 48 GB, 64 GB, or 80 GB or more of VRAM keeps the whole model resident and steps the quant up (UD-Q4_K_XL, then Q6_K, then Q8_0). Those single-card rows are marked `untested, estimated`. Two 32 GB-class GPUs are a tested Strata row: `--layer-split auto` across both cards, UD-Q4_K_XL, prefill 512, one slot. Volta and Turing cards, including V100 (sm_70), use the cuda12 package. More than two GPUs, or a driver older than CUDA 12, keeps llama.cpp tensor split and the install says so. A slow disk, or a box with no matching row, stays on llama.cpp. A CPU without AVX2 builds Strata from source with `-DSTRATA_ISA_FLOOR=avx` and `-DSTRATA_GEOMETRY=q4_lite`. Otherwise the cuda12 or cuda13 package follows the driver CUDA version from `nvidia-smi`.

---

<!--  ── NEED HELP ───────────────────────────────────────────── -->
## Need Help?

Stuck on setup, or want OpenMono on your own servers? We install and support private OpenMono deployments — contact us, book a call, and we'll walk you through getting it running on your hardware. Pick your hardware. We handle the rest.

<div align="center">
  <a href="https://openmonoagent.ai/contact">
    <img src="https://img.shields.io/badge/Need_Help%3F-Book_a_call-FF8C00?style=for-the-badge&labelColor=555555" alt="Need help? Contact us to book a setup call" />
  </a>
</div>

---

<!--  ── DOCS ────────────────────────────────────────────────── -->
## Docs

<table width="100%" style="border-collapse:collapse;background:#111111;border:1px solid #232323;border-radius:4px;">
  <tr>
    <td width="30%" style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/ROADMAP.md"><code style="font-size:12px;">Roadmap</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">What's next</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/SETUP.md"><code style="font-size:12px;">Setup &amp; commands</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">Daily commands, TUI vs classic, flags</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/DEPLOYMENT-MODES.md"><code style="font-size:12px;">Deployment modes</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">Single-box vs split-box, server-ops runbook</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/ARCHITECTURE.md"><code style="font-size:12px;">Architecture</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">.NET CLI + llama.cpp + Docker, full diagram</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/MODELS.md"><code style="font-size:12px;">Models &amp; reasoning</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">Model tiers, reasoning mode, provider config</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/CONFIG.md"><code style="font-size:12px;">Configuration</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">settings.json, providers, permissions, MCP servers</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/CONFIG.md#host-bridge-openmono-agent---host"><code style="font-size:12px;">Host bridge</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">Whole-machine mode: consent, daemon, host-bridge.json</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/PLAYBOOKS.md"><code style="font-size:12px;">Playbooks</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">YAML workflows, typed params, checkpoint/resume</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/graphify.md"><code style="font-size:12px;">graphify</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">Semantic code graph, 25+ languages</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/code-review-graph.md"><code style="font-size:12px;">code-review-graph</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">Structural call graph via MCP</sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;border-right:1px solid #232323;"><a href="docs/SETUP.md#vs-code--cursor-extension"><code style="font-size:12px;">VS Code extension</code></a></td>
    <td style="padding:9px 16px;border-bottom:1px solid #1A1A1A;"><sub style="color:#C8C8C0;">Chat panel for VS Code 1.85+ · also works in Cursor · <a href="https://marketplace.visualstudio.com/items?itemName=StartupHakk.openmono-agent">Marketplace</a></sub></td>
  </tr>
  <tr>
    <td style="padding:9px 16px;border-right:1px solid #232323;"><a href="docs/CONTRIBUTING.md"><code style="font-size:12px;">Contributing</code></a></td>
    <td style="padding:9px 16px;"><sub style="color:#C8C8C0;">How to contribute</sub></td>
  </tr>
</table>

<br/>

<table width="100%" style="border-collapse:collapse;background:#111111;border:1px solid #232323;border-radius:4px;">
  <tr><td style="padding:14px 18px;">
    <span style="display:inline-block;background:#FF8C00;color:#0D0D0D;padding:2px 10px;border-radius:12px;font-size:10px;font-weight:700;letter-spacing:0.06em;">PUBLIC BETA</span>&nbsp;&nbsp;<sub style="color:#C8C8C0;">Early access is open — we're shipping updates fast. Try it out and tell us what you'd like to see next.</sub>
  </td></tr>
</table>

---

## Contributing

<table width="100%" style="border-collapse:collapse;background:#111111;border:1px solid #232323;border-radius:4px;">
  <tr><td style="padding:16px 18px 10px;">
    <sub style="color:#C8C8C0;">OpenMono is early and moving fast. Contributions are welcome — new tools, providers, LSP servers, playbooks, bug fixes, or docs.</sub>
  </td></tr>
  <tr><td style="padding:0 18px 14px;">
    <a href="docs/CONTRIBUTING.md"><code style="font-size:11px;">→ Read the contributing guide before opening a PR</code></a>
  </td></tr>
</table>

---

<div align="center">
  <br>
  <em>"AI shouldn't be a subscription you rent. It should be infrastructure you own —<br>sitting on your desk, serving your code, answering only to you."</em><br><br>
  <sub>— Startup Hakk</sub>
</div>

<br>

<div align="center">
  <a href="https://openmonoagent.ai/contact"><strong>Need Help?</strong></a> · <a href="docs/CONTRIBUTING.md"><strong>Contributing</strong></a>
</div>

<br>

<div align="center">
  <a href="https://startuphakk.com"><img src="docs/assets/STARTUP-HAKK-logo.jpg" alt="StartupHakk" width="140" /></a><br>
  <sub>GNU AFFERO GENERAL PUBLIC LICENSE v3.0 · © 2026 StartupHakk</sub>
</div>
