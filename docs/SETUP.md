# Setup & Commands

> [!NOTE]
> **December 2026 defaults.** Muse Glimmer 1.5 30B is the default on a 24 GB or larger NVIDIA card, two 32 GB Volta GPUs, and a Ryzen 9 7940HS brick with 32 GB RAM. Qwen4-35B-A3B on Strata stays the default on 8 to 16 GB NVIDIA cards that match a row in `scripts/qwen4-profiles.json`. **Qwen3.8-Flash-Next (Strata)** is opt-in only, on 48 GB-class boxes (`--model=flash-next`). Other Linux boxes default to Qwen3.8-27B or Bonsai on llama.cpp; see [MODELS.md](MODELS.md) and [WHICH-MODEL.md](WHICH-MODEL.md). On a qualifying box the server is an OpenAI-compatible API at `http://127.0.0.1:7474/v1`. See [STRATA.md](STRATA.md) for requirements, install/start/stop, dual-box relay, and switching back to the legacy llama.cpp path (`OPENMONO_INFERENCE_BACKEND=llama`).

## Requirements

| | |
|--|--|
| **OS** | Ubuntu and Ubuntu derivatives (tested on Ubuntu 24.04 LTS) · **macOS 14+** (Sonoma/Sequoia) |
| **GPU mode** (Linux) | NVIDIA GPU · 8 GB VRAM minimum (an 8 GB card needs 28 GiB of RAM for Qwen4) · 24 GB recommended |
| **CPU mode** (Linux) | 24 GB RAM |
| **Apple Silicon** (macOS) | M1+ · **48 GB+ unified memory recommended** (tested) · 24–47 GB and 16–23 GB run Bonsai with a tighter context · 16 GB minimum |
| **Disk** | ~22 GB free for the llama.cpp models (model + ~900 MB vision projector). Qwen4 on Strata needs about 70-80 GB; setup checks free space before it downloads. |

> [!NOTE]
> Both Linux and macOS use the same install command — the installer detects your OS and architecture automatically. Intel Macs are supported in **agent-only** mode; native inference requires Apple Silicon. See [macOS notes](#macos-notes) below.

---

## Step 1 — Install

```bash
bash <(curl -fsSL https://raw.githubusercontent.com/StartupHakk/OpenMonoAgent.ai/refs/heads/main/get-openmono.sh)
```

The installer will ask you one question before it does anything:

> [!IMPORTANT]
> ### What do you want to install on this machine?
>
> 1. **Both** — agent + inference server on one box (single-box mode)
> 2. **Inference server only** — inference box that runs the model (dual-box mode)
> 3. **Agent only** — laptop/workstation that talks to a remote inference server
>
> *Picking **2** or **3**? See the [Dual-box setup](#dual-box-setup) section below for the final connection steps.*


| Option | Pick this if… |
|--------|--------------|
| **1 — Both** | You have one machine and want everything on it |
| **2 — Inference** | Dedicated inference box — do this first, then run option 3 on your agent box |
| **3 — Agent** | Your agent box — run this after option 2 is set up on the inference box |

> [!TIP]
> Not sure? Pick **1**. If you have a GPU, this is the best starting point. If you're on CPU, make sure you have at least 24 GB RAM — the machine needs to run both the model and the agent. If you'd rather keep model load on a separate machine, go for **2** and **3**.

---

## Step 2 — During setup

The install runs in two phases, each with its own `[1/8]` → `[8/8]` progress.

**Phase 1** installs prerequisites: Docker, .NET 10 SDK 10.0.403+ / runtime 10.0.14 (the October 2026 security patch), build tools, and the NVIDIA stack if a GPU is found. If an older .NET 10 SDK is already present, setup offers to install the patched SDK side-by-side; non-interactive runs do so automatically (`OPENMONO_DOTNET_UPDATE=0` opts out).

**Phase 2** downloads the model, builds Docker images, and starts the inference server.

### GPU prompt

If an NVIDIA GPU is detected, Phase 1 asks:

```
  NVIDIA GPU Detected
  Would you like to install on GPU? (Y/n):
```

Say **Y**.

### Reboot (GPU driver installs only)

If the NVIDIA drivers are being installed fresh, a reboot is required:

```
  NVIDIA drivers installed — reboot required
  Would you like to reboot now? (Y/n):
  ℹ  After reboot, run: ~/openmono.ai/openmono setup
```

> [!IMPORTANT]
> After rebooting, use the **full path** — `openmono` won't be on your PATH until setup fully completes:
> ```bash
> ~/openmono.ai/openmono setup
> ```
> The installer picks up at Phase 2 automatically.

### Model download

The only slow step. The installer picks the model from your GPU **and** system RAM.
RAM is what Linux reports, which is a little under the marketed size (a 32 GB box
reports about 30 GiB). The full policy is in [MODELS.md](MODELS.md).

| GPU / RAM | Model | Size | Accuracy | Context |
|-----------|-------|------|----------|---------|
| NVIDIA 8 GB, 28 GiB+ RAM | Qwen4-35B-A3B UD-Q4_K_XL (Strata) | ~36 GB | - | 64k; 256k from 56 GiB |
| NVIDIA 12 GB, 12 GiB+ RAM | Qwen4-35B-A3B UD-Q4_K_XL (Strata); UD-IQ4_XS at 12-27 GiB | ~36 GB / ~32 GB | - | 32k at 12-27 GiB; 64k at 28-55 GiB; 256k from 56 GiB |
| NVIDIA 16 GB, 12 GiB+ RAM | Qwen4-35B-A3B UD-Q4_K_XL (Strata); UD-IQ4_XS at 12-27 GiB | ~36 GB / ~32 GB | - | 32k at 12-27 GiB; 64k at 28-55 GiB; 256k from 56 GiB |
| NVIDIA 24 GB, any RAM | Muse Glimmer 1.5 30B UD-Q4_K_XL plus DFlash-2 | ~17.6 GB | - | 131k |
| NVIDIA 32 GB (one card), any RAM | Muse Glimmer 1.5 30B UD-Q4_K_XL plus DFlash-2 | ~17.6 GB | - | 131k |
| NVIDIA 48 GB (one card), any RAM | Muse Glimmer 1.5 30B UD-Q4_K_XL plus DFlash-2 | ~17.6 GB | - | 131k |
| NVIDIA 64 GB (one card), any RAM | Muse Glimmer 1.5 30B UD-Q4_K_XL plus DFlash-2 | ~17.6 GB | - | 131k |
| NVIDIA 80 GB+ (one card), any RAM | Muse Glimmer 1.5 30B UD-Q4_K_XL plus DFlash-2 | ~17.6 GB | - | 131k |
| Two NVIDIA 32 GB Volta cards, any RAM | Muse Glimmer 1.5 30B UD-Q4_K_XL plus DFlash-2 | ~17.6 GB | - | 262k |
| No GPU, CPU without AVX2 | Qwen4-35B-A3B UD-IQ4_XS (Strata, built from source) | ~32 GB | - | 64k |
| RTX 3060 12 GB, under 12 GiB or 28 GiB+ RAM | Inkling 2 Mini (Strata 0.2.22) | ~10.5 GB | - | 32k under 12 GiB; 64k from 28 GiB |
| AMD 780M iGPU, Ryzen 9 7940HS brick, 32 GB RAM | Muse Glimmer 1.5 30B UD-Q4_K_XL plus DFlash-2 (llama.cpp Vulkan RADV, depth 7) | ~17.6 GB | - | 32k |
| AMD 780M iGPU (iGPU mode), under 28 GiB RAM | Ternary-Bonsai-2-27B **PQ2_0** | ~7.2 GB | 27B (ternary) | 168k |
| Opt-in: NVIDIA 24 GB+ and 48 GB-class RAM (`--model=flash-next`) | Qwen3.8-Flash-Next (Strata) | ~70 GB | Full | Set by Strata |
| Fallback: NVIDIA 24 GB+, no Qwen4 | Qwen3.8-27B-UD-Q4_K_M | ~15.5 GB | Full | 168k |
| Fallback: NVIDIA 16 GB, no Qwen4 | Qwen3.8-27B-UD-IQ3_XXS | ~12 GB | Lower | 96k |
| Fallback: NVIDIA 12 GB, no Qwen4 | Ternary-Bonsai-2-27B **PQ2_0** | ~7.2 GB | 27B (ternary) | 96k |
| Fallback: NVIDIA 8 GB, under 28 GiB RAM | Qwen3.6-35B-A3B-UD-Q4_K_XL | ~17.6 GB | Standard | 96k |
| CPU only (with AVX2) | Qwen3.6-35B-A3B-UD-Q4_K_XL | ~17.6 GB | Standard | 168k |

- Size is the model download. Strata rows also download the draft layer (~1.7 GB), and
  Strata's setup writes about 30-34 GB more next to the model.
- Qwen4 and Inkling run with vision off. The other rows ship with vision on, including the Muse Glimmer 1.5 30B rows (about 1.66 GB `mmproj` projector; opt out with `OPENMONO_VISION_ENABLED=0` or `--vision=off`).
- A 32 GB card counts as a 24 GB-class card. Cards with 20-23 GB use the 24 GB rows for
  Qwen4 and the 16 GB fallback.
- The RTX 3060 12 GB gets Qwen4 at 12-27 GiB and Inkling 2 Mini otherwise. See
  [RTX 3060 12GB](#rtx-3060-12gb).
- A fallback row is used when Qwen4 can't run: a slow disk, a driver older than CUDA 12,
  or less RAM than the Qwen4 row needs.

Model, vision and parallel slots are hardware-defaulted — none of the three is
asked. Pass `--options` to choose them yourself, or `--model=<name>` to pin one.
(The role and GPU prompts in Phase 1 still ask; see above.)

The installer also downloads the **multimodal projector** (mmproj, ~900 MB) for each model, which enables vision. A reduced context size is set automatically to keep the projector within VRAM/RAM budget. To disable vision and recover the extra context, see [disabling vision](#vision) below.

> [!NOTE]
> These are the default models for each tier. If you have more VRAM or RAM available, you can swap to a higher quant for better accuracy — or a lower quant to free up memory. Context size is also configurable: a larger window gives the agent more working memory but requires more RAM. Both can be changed in `settings.json` via `llm.model` and `llm.contextSize`, or by editing `docker/docker-compose.override.yml` directly.

To override auto-detection:

```bash
openmono setup --gpu     # force GPU (NVIDIA only)
openmono setup --cpu     # force CPU
```

> [!NOTE]
> On an AMD Ryzen 9 7940HS box, setup asks whether to run on the CPU (**1**) or on
> the Radeon 780M iGPU (**2**). The iGPU choice changes a kernel setting and needs a
> reboot. Setup remembers it, and `openmono setup --cpu` switches back to CPU mode.
> With the iGPU and 32 GB RAM, setup installs Muse Glimmer 1.5 30B UD-Q4_K_XL plus the DFlash-2 Q4_K_M drafter on llama.cpp Vulkan RADV, draft depth 7, 32K context, flash attention on, effort medium. The previous Qwen4 Vulkan rows stay available with `--qwen4-profile=7940hs-vulkan-iq4` or `--qwen4-profile=7940hs-vulkan`. Under 28 GiB the iGPU gets Ternary-Bonsai-2-27B PQ2_0. ROCm muse-inference is the second engine on this brick; see [WHICH-MODEL.md](WHICH-MODEL.md). `openmono upgrade` keeps the box on the same kind of image (CUDA, Vulkan or CPU) and prints a setup hint when Glimmer is the new default.

> [!NOTE]
> You may see a `.NET SDK not installed` warning at the start of Phase 2 — safe to ignore. The SDK was just installed but the current shell session hasn't loaded it yet.

> [!TIP]
> Full install log is saved to `~/.openmono/logs/setup-<timestamp>.log`

---

## Step 3 — After install

When setup finishes you'll see:

```text
────────────────────────────────────────────────────────────
  Setup Complete
────────────────────────────────────────────────────────────

  ✓ OpenMono.ai is ready to use!

  Your machine is configured for single-box mode (agent + inference).

  Next steps:
    1. cd your-project/
    2. openmono agent                 # Start the agent

  Other commands:
    openmono status              # Show llama-server status
    openmono config             # Configure settings

  Troubleshooting:
    If openmono or docker are not found, reload your shell:
      newgrp docker     # Activate docker group (Linux only)
      source ~/.bashrc  # Reload shell config (bash)
      exec $SHELL       # Reload shell

  Full help: openmono --help
────────────────────────────────────────────────────────────
```

Reload your shell so the `openmono` command is on your PATH:

```bash
source ~/.bashrc    # macOS / zsh: source ~/.zshrc
```

> [!NOTE]
> On macOS there's no `docker` group — skip the `newgrp docker` step. If `openmono` isn't found, run `source ~/.zshrc` or open a new terminal.

If `openmono` or `docker` are still not found after that:

```bash
newgrp docker      # activate docker group without logging out
exec $SHELL        # reload shell
```

Confirm the inference server is running:

```bash
openmono status
```

---

## Step 4 — Run the agent

Navigate to any project and start the agent:

```bash
cd your-project/

openmono agent            # TUI — interactive panel layout (default)
openmono agent --classic  # CLI — plain scrolling terminal
```

Once it's running, just type what you need in plain English:

```
Explain what this codebase does
Find all usages of AuthService
Fix the failing tests in UserController
Refactor this function to be async
Add error handling to the payment flow
```

OpenMono navigates your codebase, proposes solutions, and executes changes with full transparency. You stay in control throughout — the agent shows its work at every step and asks before writes and commands. Read-only tools are auto-approved.

> [!TIP]
> Type `/think` to enable step-by-step reasoning mode — best for complex bugs, large refactors, and architecture decisions. Turn it off for simple lookups and quick edits.

---

## Step 5 — Daily use

```bash
openmono start      # start the inference server
openmono stop       # stop everything
openmono restart    # restart the inference server
openmono status     # container · model status
openmono logs       # tail live inference logs
openmono upgrade    # reconcile all components to pinned versions (asks before a new default model)
openmono help       # list all commands
```

→ [Upgrade & component versioning reference](CONFIG.md#upgrade--component-versioning)

---

## macOS notes

macOS is supported alongside Linux — the same install command works on both, and the installer routes to the macOS path automatically when it detects Darwin.

```bash
bash <(curl -fsSL https://raw.githubusercontent.com/StartupHakk/OpenMonoAgent.ai/refs/heads/main/get-openmono.sh)
```

### How macOS differs from Linux

| | Linux | macOS (Apple Silicon) |
|--|-------|------------------------|
| **Inference** | llama.cpp in Docker (CUDA/CPU) | llama.cpp native on the host (Metal GPU) |
| **Agent sandbox** | Docker | Docker (Docker Desktop or Colima) |
| **Acceleration** | NVIDIA CUDA | Apple Metal — automatic |
| **Connection** | localhost | container reaches the host via `host.docker.internal` |

On Apple Silicon the model runs **natively** so it can use the Metal GPU and unified memory directly — Docker can't pass the GPU through on macOS. The agent still runs in a Docker container and talks to the native llama-server. Inference config is written to `~/.openmono/settings.json` and the generated API key is stored in `docker/.env`.

### Prerequisites (installed automatically)

Phase 1 installs, via Homebrew where needed:

- **Homebrew** + **Xcode Command Line Tools**
- Core tools: `git`, `curl`, `jq`, `cmake`, `ripgrep`, `openblas`, `pkg-config`, `python3` (3.10+)
- **llama.cpp** (Metal backend) — Apple Silicon only
- **Docker** — Docker Desktop if present, otherwise Colima is installed and started
- **.NET 10 SDK 10.0.403+** (runtime 10.0.14) — installed to `~/.dotnet`; an older 10.x is upgraded side-by-side after a prompt

### Model tiers (Apple Silicon unified memory)

The installer reads `hw.memsize` and picks the model for your memory tier:

| Unified memory | Model | Accuracy | Context (vision on) | Status |
|----------------|-------|----------|---------------------|--------|
| 48 GB+ | Qwen3.6-35B-A3B-UD-Q4_K_XL | Full | 192k (168k) | ✅ Recommended / tested |
| 24–47 GB | Ternary-Bonsai-2-27B **PQ2_0** | 27B (ternary) | 64k | Default; newer Metal path |
| 16–23 GB | Ternary-Bonsai-2-27B **PTQ1_0** | 27B (ternary) | 16k | Default; ~8–10 tok/s on a 16 GB M4 mini (see [MODELS.md](MODELS.md)) |

> [!IMPORTANT]
> **48 GB+ unified memory is the recommended, tested configuration** — full-accuracy 35B model at the full 192k context. 24–47 GB and 16–23 GB Macs default to **Bonsai** (PQ2_0 / PTQ1_0), which replaced the old 9B fallback: at ~7.2 GB and ~5.9 GB of weights it leaves the headroom unified memory needs while still being a real 27B. Bonsai is the newer Metal path, so `--model=qwen` is the escape hatch if a Mac of that size misbehaves — on the Qwen tiers a 32 GB Mac gets 64k (48k with vision) and a 16 GB Mac gets 16k (12k). 16 GB is the hard floor: below it the full and inference roles refuse to install — use the **agent** role and point it at a separate inference server. Vision (mmproj) downloads automatically and trims the context on the Qwen tiers to keep the encoder within the memory budget; the Bonsai presets are already sized for it, so vision costs them nothing.

### Intel Macs

Intel Macs have no Metal GPU and no unified memory, so native inference is unsupported. The installer allows only the **agent** role on Intel — it runs the agent locally and connects to a separate Apple Silicon or Linux inference box (see [Dual-box setup](#dual-box-setup)).

---

## Qwen4-35B-A3B

OpenMonoAgent.ai installs Qwen4 when `scripts/qwen4.sh` matches an auto row in `scripts/qwen4-profiles.json`. After December 2026 routing, auto Qwen4 is the 8 to 16 GB NVIDIA ladder. The tested auto rows are one 12 GB-class GPU with 16 GB-class RAM (`12gb-ram16`) and one 8 GB-class GPU with 32 GB-class RAM (`8gb-ram32`, UD-Q4_K_XL). The 24 GB, 48 GB, 64 GB, 80 GB, and two 32 GB GPU rows remain opt-in with `--qwen4-profile`. Larger single-card RAM tiers scale the expert cache, resident budget, and context, and are marked `untested, estimated`. Force a row:

```bash
openmono setup --model=qwen4
openmono setup --qwen4-profile=12gb-ram16
openmono setup --qwen4-profile=24gb-ram64
openmono setup --qwen4-profile=llama
```

`llama` keeps llama.cpp. A CPU without AVX2 is built from source (`-DSTRATA_ISA_FLOOR=avx`, `-DSTRATA_GEOMETRY=q4_lite`). That path installs or checks the CUDA toolkit (12 or 13, matching the driver) and requires `nvcc` on PATH before cmake. Two 32 GB GPUs use Strata `--layer-split auto`. More than two GPUs, or a driver older than CUDA 12, uses llama.cpp tensor split and the install says why.

Reuse GGUFs you already have, and move the Caddy gateway off 7480 (Strata's control server often uses that port):

```bash
openmono setup --model=qwen4 --models-dir "$HOME/qwen4/models" --gateway-port 47480
```

`OPENMONO_MODELS_DIR` and `OPENMONO_GATEWAY_PORT` are the same switches. If 7480 is busy and you do not pin a port, setup picks the next free port and writes `GATEWAY_PORT` in `docker/.env`. The install checks free disk first (CUDA toolkit about 4 GiB when a source build needs it, Strata source and build, the OpenMonoAgent image, the Caddy image, about 32 GB for UD-IQ4_XS unless those files are already in the models dir, and the 30-34 GB that Strata's setup writes next to them) and stops if there is not enough room. See [Qwen4-35B-A3B](../README.md#qwen4-35b-a3b).

## RTX 3060 12GB

This branch installs Inkling 2 Mini on Strata 0.2.22 when `nvidia-smi` reports an RTX 3060 12GB and no Qwen4 row matches (a 32 GB RAM box). A 3060 with 16 GB-class RAM matches Qwen4 `12gb-ram16` instead. Pass `--model=inkling-2-mini` to keep Inkling on that box. A 3060 Ti, a 3060 with 8 GB, and every other GPU keep the stock installer. Pass `--options` or `--model=qwen` to keep the stock model on the 3060 as well.

```bash
bash <(curl -fsSL https://raw.githubusercontent.com/StartupHakk/OpenMonoAgent.ai/refs/heads/3060-12GB/get-openmono.sh) 3060-12GB --full
```

What setup writes, only on that card:

| | 32 GB RAM (measured) | 16 GB RAM (estimate, not measured) |
|--|--|--|
| Model | Inkling 2 Mini, Strata SQ-10 pack | same pack |
| Server | Strata **0.2.22** (`strata launch`, not the older Qwen clone) | same |
| KV cache | k8v8 (q8) | k8v4 |
| Context | **64K** default, **128K** allowed | **32K** cap |
| Slots | 1 | 1 |
| Drafter | Strata auto drafter on | same |
| Reasoning | `llm.reasoning_effort` = `low` | same |
| Vision | off (the card is full at about 11.5 GB) | off |

The SQ-10 pack does not fit entirely in 12 GB. Strata keeps about **8.6 GB of experts in host RAM** and computes those on the CPU. The installer does not pin that split; the 0.2.22 engine does it. Weights: [strata-engine/Inkling-2-Mini-Strata](https://huggingface.co/strata-engine/Inkling-2-Mini-Strata) (`Inkling-2-Mini-SQ-10.strata`, 10.47 GB).

Strata listens on the LAN (`--access lan`, port 7474) with the same API key as `docker/.env`, so the agent container reaches it through `host.docker.internal`. `INFERENCE_BACKEND=strata` and `~/.openmono/rtx3060-12gb.env` mean `openmono agent` will not start the old llama.cpp container when the endpoint is loopback and nothing is listening. That container's Qwen 27B does not fit this card.

### Measured on the reference box (32 GB, stock 170 W)

| | |
|--|--|
| Decode, short | 66.3 tok/s (median of 3×512) |
| Prefill | about 853 tok/s at 17K, 806 tok/s at 30K |
| VRAM | 11.5 GB |
| Decode at a full window | 13.0 tok/s at 64K, 10.9 at 128K, 5.3 at 256K, no OOM |
| Coding | 22/22 hidden tests on 4 OMA tasks, 131 s, 15 tool calls, 0 failed |
| RAM used | about 11.5 GB at 32K and 14.7 GB at 256K |

256K fits, and it is slow. The profile allows 128K and starts at 64K. k8v4 was slightly slower on the short coding run (63.7 tok/s, 156 s) and is reserved for the 16 GB estimate.

### 16 GB RAM

Not tested on this card. The detector selects it when MemTotal is under 24 GiB (a 32 GB machine reports about 30 GiB). By default it is only installed below 12 GiB, because 12-27 GiB uses Qwen4 `12gb-ram16`; `--model=inkling-2-mini` installs it at 12-23 GiB. Context is capped at 32K and the KV cache is k8v4, which measured 63.7 tok/s on the 32 GB box. **A larger context will swap.** Do not raise it on a 16 GB machine.

### Overclock

Opt-in. Clocks stay at stock unless `OPENMONO_RTX3060_OC=1` is set before setup or `install-services`. That installs a boot service (`openmono-rtx3060-oc.service`), because the NVML offsets reset at reboot. The service sets:

- power limit **212 W** (the card's max; stock is 170 W)
- core **+150 MHz**
- memory **+2000 MHz**

A 10-minute soak at that point passed 235/235 checks, no Xid errors, 68 C peak. Core +200 MHz crashed with Xid 13 and 43 and is not used. Gain versus stock: Inkling decode **71.5 tok/s (+7.8%)**, prefill **949.6 tok/s**.

The service checks every 15 seconds. It restores stock and stays there on a kernel Xid, a GPU temperature of **83 C** or higher, or a failed check (the offsets did not stick, or `nvidia-smi` cannot read the card). After that backoff it does not apply again until you clear the latch. sudo is limited to `/usr/local/sbin/openmono-rtx3060-oc` (`status`, `apply`, `restore`, `watch`). The helper refuses to change any card that is not an RTX 3060 12GB.

Opt in at install time:

```bash
OPENMONO_RTX3060_OC=1 openmono setup
```

Or later (`install-services` installs the helper only when the variable is `1`):

```bash
OPENMONO_RTX3060_OC=1 bash scripts/rtx3060-12gb.sh install-services
bash scripts/rtx3060-12gb.sh oc-disable    # stock clocks, stays off across reboots
bash scripts/rtx3060-12gb.sh oc-restore    # stock clocks once
bash scripts/rtx3060-12gb.sh oc-enable     # clear a backoff and apply at boot
```

Strata itself starts at boot as `openmono-rtx3060-strata.service`.

### Revert

```bash
bash scripts/rtx3060-12gb.sh revert
```

That stops Strata, disables both boot services, restores stock clocks, and removes `~/.openmono/rtx3060-12gb.env`. The model file is kept. `docker/.env` stays on `INFERENCE_BACKEND=strata` so the old llama.cpp container is not started. To go back to the stock 12 GB model, check out `main` and run `openmono setup`.

To remove the helper as well:

```bash
sudo rm /etc/sudoers.d/openmono-rtx3060-oc /usr/local/sbin/openmono-rtx3060-oc \
  /etc/systemd/system/openmono-rtx3060-strata.service \
  /etc/systemd/system/openmono-rtx3060-oc.service \
  /etc/openmono/rtx3060-oc.disabled
sudo systemctl daemon-reload
```

Reasoning effort is `llm.reasoning_effort` in `~/.openmono/settings.json` (or `OPENMONO_REASONING_EFFORT`). Remove the key to let the model profile decide. There is no effort proxy.

---

## Dual-box setup

Run the model on a dedicated inference box and connect from your laptop over the internet. No port forwarding required — the tunnel is established outbound from the inference box.

> On the same LAN/VPN, or running the agent on a server box? See
> [DEPLOYMENT-MODES.md](DEPLOYMENT-MODES.md) — it covers single-box mode, the
> direct-LAN split (no relay account), and the server-ops runbook (pull a repo,
> deploy, troubleshoot a backend).

![Dual-box setup diagram](assets/dual-box-server.png)

### Step 1 — Install on the inference box (option 2)

On the inference box, run the installer and pick **2 — Inference server only**:

```bash
bash <(curl -fsSL https://raw.githubusercontent.com/StartupHakk/OpenMonoAgent.ai/refs/heads/main/get-openmono.sh)
```

Select **2** when prompted. The installer downloads the model and starts llama-server. No agent is installed on this machine.

Confirm it's running:

```bash
openmono status
```

### Step 2 — Register the inference box with the relay

Still on the inference box, run tunnel setup:

```bash
openmono tunnel setup
```

You'll receive a one-time verification code. Enter it at [app.openmonoagent.ai](https://app.openmonoagent.ai) — you'll get an email with a step-by-step guide including your relay endpoint and API key.

> [!NOTE]
> The code expires in 15 minutes.

Then start the tunnel:

```bash
openmono tunnel start
```

Confirm the tunnel is up:

```bash
openmono tunnel status
```

### Step 3 — Install on the laptop (option 3)

Once the inference box is running and the tunnel is up, switch to your laptop and run the installer there:

```bash
bash <(curl -fsSL https://raw.githubusercontent.com/StartupHakk/OpenMonoAgent.ai/refs/heads/main/get-openmono.sh)
```

Select **3** when prompted. This installs the agent but skips Docker, model download, and llama-server — the laptop needs no GPU.

### Step 4 — Point the agent at the relay

Using the endpoint and API key from the email in Step 2:

```bash
openmono config set llm.endpoint http://relay.openmonoagent.ai:<port>
openmono config set llm.api_key --key-stdin   # paste the token; it is not echoed
```

### Step 5 — Run the agent

```bash
cd your-project/
openmono agent
```

The agent on your laptop sends requests through the relay to the inference box.

> [!NOTE]
> Don't have a relay account? Sign up free at [app.openmonoagent.ai](https://app.openmonoagent.ai).

---

### Tunnel commands (inference box)

```bash
openmono tunnel start    # start the frpc tunnel
openmono tunnel stop     # stop the tunnel
openmono tunnel restart  # restart
openmono tunnel status   # show tunnel state + configured target
openmono tunnel logs     # tail frpc logs
```

---

### Troubleshooting

> [!CAUTION]
> **401 Unauthorized** — the API key on your laptop doesn't match the one on the inference box.
>
> Check both values:
> ```bash
> # On the inference box
> grep LLAMA_API_KEY docker/.env
>
> # On the laptop
> openmono config get llm.api_key
> ```
> If they differ, copy the inference box value to the laptop:
> ```bash
> openmono config set llm.api_key --key-stdin   # paste the inference box value
> ```

> [!NOTE]
> **`dotnet --list-sdks` exits 137 on macOS** — the OS killed the .NET host
> before it started (`Taskgated Invalid Signature`). A previous install rewrote
> `~/.dotnet/dotnet` in place, and macOS keeps the old code-signature state for
> that file even though the binary is valid. Setup detects this and re-creates
> the host automatically; to fix an existing install by hand:
> ```bash
> cd ~/.dotnet
> cp -p dotnet .dotnet.new && mv -f .dotnet.new dotnet
> ./dotnet --list-sdks
> ```

---

## Vision

Vision is **on by default on inference boxes**, and **asked during install only
with `--options`** — the llama.cpp and Strata installers otherwise take the
default, because on those boxes the choice controls a real ~900 MB download. On
an **agent box** nothing
is asked: whether the remote endpoint actually serves images is detected at
startup from the server's own `/props` capabilities (`modalities.vision`), so
there is no install-time guess to go stale. The install choice is persisted to
`~/.openmono/settings.json` under `"inference": { "vision_enabled": true }`,
which is the single source of truth for every launch path (extension,
host-bridge, and compose all mount `~/.openmono` into the agent container).
An explicit value there also overrides the agent-side auto-detection — to
change it later:

```bash
openmono config set inference.vision_enabled true    # allow image input
openmono config set inference.vision_enabled false   # text only
```

The `OPENMONO_VISION_ENABLED=1` environment variable still works as a one-off
override when the setting is unset. Non-interactive installs take the default:
vision **on** for Strata (it needs ~1–2 GB extra headroom — opt out with
`STRATA_VISION=no`) and the catalog default on llama.cpp (on when the model
ships a projector). Host-native Muse Glimmer 1.5 30B also
enables vision by default: setup downloads the 1.66 GB `mmproj` projector and
`scripts/glimmer.sh` passes `--mmproj`. Opt out with `OPENMONO_VISION_ENABLED=0`
or `--vision=off`, or start once without it with `bash scripts/glimmer.sh serve --no-vision`. To toggle
the projector weights themselves, re-run `openmono setup` — or on an existing
Strata install: `STRATA_VISION=yes bash scripts/strata.sh install` (reconfigures
without re-downloading the base model).

### Attaching images in chat

Use the `@filename` syntax to attach an image alongside your message:

```
@screenshot.png what's wrong with this UI?
@diagram.jpg explain this architecture
```

Supported formats: PNG, JPG, JPEG, GIF, WebP. Images are automatically compressed before being sent — see [Image compression](#image-compression) below.

You can also ask the agent to read an image file directly:

```
Read src/assets/logo.png and describe it
```

### Tuning

**Image token budget** — controls how many tokens each image is allocated in the context window. Set in `docker/docker-compose.override.yml`:

```
--image-min-tokens 1024   # minimum tokens per image (lower = faster, less detail)
--image-max-tokens 1280   # cap per image — raise to 2048 for more detail, costs more context
```

A single image at the default budget uses ~1024–1280 tokens. If you're sending multiple images per message, reduce `--image-max-tokens` to keep context usage predictable.

**Image compression** — handled client-side by [SkiaSharp](https://skiasharp.net/) before the image reaches the model:

- Images above ~1.3 MP (≈ 1280×1024) are resized down, keeping aspect ratio
- Re-encoded as JPEG at 90% quality
- This happens transparently in the CLI — the model always receives a compact, correctly-sized image regardless of the original file size

### VRAM usage during a vision session

VRAM at startup and VRAM mid-session are different things. When the server first loads, the model and mmproj are resident and the remaining headroom looks comfortable. During inference, two things grow on top of that: the **KV cache** (every processed token occupies space here) and a **prompt cache** (llama.cpp caches KV states from previous requests to speed up repeated context — defaults to 8192 MiB). Both accumulate as the conversation continues.

Each image adds roughly 1,000–1,280 tokens to the KV cache on top of the text. After a few exchanges the headroom that looked available at startup may be significantly reduced, and the vision encoder needs a short burst of extra VRAM each time it processes a new image. If that burst can't be satisfied, the server will crash with an out-of-memory error.

If you run into this, two knobs in `docker/docker-compose.override.yml` (or the matching `LLAMA_*` entries in `docker/.env`, e.g. `LLAMA_CACHE_RAM=2048`):

```
--cache-ram 2048    # cap prompt cache at 2048 MiB instead of the default 8192 MiB
--cache-ram 0       # disable prompt cache entirely — maximum headroom, no prefix caching
--cache-reuse 256   # raise the reuse threshold — only reuse cached KV if ≥256 tokens match;
                    # doesn't reduce cache size but avoids cache thrash on short prompts
```

### Disabling vision

The mmproj uses ~1–2 GB of VRAM/RAM and reduces the context window to compensate (e.g. 192k → 168k on the 24 GB tier). To disable it and recover that context:

1. Open `docker/.env` and clear `MODEL_MMPROJ=` (set it to empty)
2. Restore the full context size: e.g. `CTX_SIZE=196608` (the value printed during setup)
3. Restart llama-server: `docker compose up -d llama-server`

Or set `OPENMONO_VISION_ENABLED=0` to prevent the CLI from sending images without unloading the projector from the server. On a small-VRAM host you can instead keep the projector on CPU by setting `LLAMA_MMPROJ_OFFLOAD=1` in `docker/.env` (any non-empty value enables it; leave unset or empty to disable — it then costs RAM instead of VRAM).

---

## Inference tuning knobs (docker/.env)

The generated `docker/docker-compose.override.yml` resolves every runtime knob
from `docker/.env` — edit the file, then `docker compose up -d llama-server`;
no re-install. The core knobs (`CTX_SIZE`, `KV_CACHE_K/V`, `LLAMA_THREADS`, …)
are documented inline in `docker/.env.example`; it also lists the optional,
default-off llama.cpp tuning knobs (`LLAMA_SPEC_TYPE`, `LLAMA_CACHE_RAM`,
`LLAMA_CTX_CHECKPOINTS`, `LLAMA_CHECKPOINT_MIN_STEP`, `LLAMA_KV_UNIFIED`,
`LLAMA_MMPROJ_OFFLOAD`, `LLAMA_EXTRA_ARGS`) — unset means the flag is not
passed at all. Boolean knobs (`LLAMA_KV_UNIFIED`, `LLAMA_MMPROJ_OFFLOAD`) are
toggled by presence, not value: set to any non-empty value (e.g. 1) to enable,
leave unset or empty to disable.

A note on parallel slots: llama.cpp **divides** `--ctx-size` across
`--parallel N` slots — each slot sees ~`ctx/N` tokens (the server logs
`n_ctx_slot`), and KV memory is about one `ctx-size` pool, not N of them. Set
`LLAMA_KV_UNIFIED=1` to let all slots share the full pool on demand, or
raise `CTX_SIZE` instead of adding slots. (Strata behaves differently: every
slot keeps its own full-context K/V — see [STRATA.md](STRATA.md).) The agent
reads the per-slot value from the server, so its checkpoint/compaction
thresholds follow whatever the slots actually get; setting
`llm.context_size` only lowers it (it is a cap). The newer knobs above are
written only when the image build supports them — see
[MODELS.md](MODELS.md#context-window-and-parallel-users).

---

## VS Code & Cursor extension

The same agent that runs in the terminal is available as a sidebar chat panel in VS Code (1.85+) and Cursor.

### Install the extension

```bash
code --install-extension StartupHakk.openmono-agent
```

Or install a `.vsix` release directly:

```bash
code --install-extension openmono-agent-0.6.1.vsix
```

The extension is also on the [VS Code Marketplace](https://marketplace.visualstudio.com/items?itemName=StartupHakk.openmono-agent) (search `StartupHakk.openmono-agent`).

> [!IMPORTANT]
> The extension is the UI and workspace tool executor — it does **not** run the model. You still need the local OpenMono agent running on your machine (or a dual-box inference server). The extension connects to it over HTTP/SSE using ACP on port `7475`.

### Start the agent in ACP mode

Instead of `openmono agent` (which opens the TUI), use `--acp-only` to expose an ACP server that the extension connects to:

```bash
cd your-project/
openmono agent --acp-only --acp-port 7475
```

The extension auto-connects at `localhost:7475`. The ACP server binds to loopback only and requires a bearer token on every request.

The token is per container and per start. Every time the agent starts it generates a fresh random token and writes it owner-only (`0600`) to `acp.token` in that container's own token directory. `openmono agent --acp-only` (and the host bridge and `scripts/acp-smoke.sh`) create `~/.local/state/openmono/acp/port-<ACP port>/` (`$XDG_STATE_HOME` when set; `0700`) on the host, publish that port on loopback, and mount the directory into that one container at `/run/openmono/acp` (`OPENMONO_ACP_TOKEN_DIR` carries the path, never the token). The client reads the file for the port it connects to, keeps the value in memory and sends it as `Authorization: Bearer <token>`. A restart writes a new token, so the old one stops working; another container's token never works here, because its directory is mounted only into that container. A container started without that mount writes the token on a path the host cannot read.

The shared `~/.openmono/acp.token` and `OPENMONO_ACP_TOKEN` are retired: the agent neither reads nor writes them. An existing `~/.openmono/acp.token` is left in place (the agent logs once that it is unused), and a set `OPENMONO_ACP_TOKEN` only produces a warning naming the variable (never a value). Do not pass the token on a command line or commit it.

State-changing ACP requests (`POST`, `PUT`, `PATCH`, `DELETE`) must send `Content-Type: application/json`.

Open the **OpenMono Agent** panel in the VS Code sidebar, then use the commands:

| Command | What it does |
|---------|-------------|
| Start Agent for Workspace | Connects to the running agent |
| Stop Agent | Disconnects |
| Clear Session | Clears the current chat session |
| Resume Session | Resumes a previous session |
| Select Workspace Folder | Changes the workspace root |

> [!TIP]
> The extension can also auto-spawn the agent in a Docker container — this is optional. If you prefer to control the agent process yourself, always start with `--acp-only`.

---

## Web search & scraping

Web search and scraping are opt-in services that run alongside the inference server. Install them with:

```bash
openmono setup search    # SearXNG + Caddy gateway
openmono setup scraper   # Scrapling + Camoufox + gateway
openmono setup gateway   # Caddy gateway only (if you already have searxng/scrapling)
```

Once installed, the `WebSearch` and `WebFetch` tools route through the local gateway automatically — no config needed. Enable flags are written to `docker/.env`:

| Variable | Effect |
|----------|--------|
| `WEB_SEARCH_ENABLED=true` | Routes `WebSearch` through SearXNG |
| `WEB_SCRAPE_ENABLED=true` | Routes `WebFetch` through Scrapling |

Both fall back gracefully (DuckDuckGo / direct fetch) when the gateway is unavailable.

→ [Architecture: web services](ARCHITECTURE.md#inference-side-web-services-caddy-gateway)

---

## Slash commands

| Command | What it does |
|---------|-------------|
| `/help` | List all commands and keyboard shortcuts |
| `/think` | Toggle step-by-step reasoning mode |
| `/plan` | Restrict agent to read-only tools for safe exploration |
| `/mode` | Toggle between Plan (read-only) and Build mode |
| `/model` | List the models advertised by the active backend |
| `/model refresh` | Re-query the backend's model list |
| `/model <name\|index>` | Change the model name sent to the active provider |
| `/compact [focus]` | Summarize history to free up context |
| `/checkpoint` | Summarize history into a checkpoint to free context |
| `/undo [n]` | Revert the last n file changes |
| `/resume [id]` | Resume a previous session |
| `/export [format] [path]` | Export as `markdown`, `json`, or `html` |
| `/status` | Turn count, token usage, model, working directory |
| `/stats` | Token and tool call statistics |
| `/init` | Generate an `OPENMONO.md` for the current project |
| `/clear` | Clear context and start fresh |
| `/debug` | Toggle verbose debug output |
| `/retry` | Resend the last message |
| `/btw <question>` | Ask a quick aside without touching tools or main context |
| `/host [status\|on\|off]` | Show or switch host scope (sandboxed vs whole-machine) |
| `/git [name\|off\|add]` | List git auth profiles / switch this session's profile / wizard to create one (`docs/GIT-AUTH.md`) |
| `/prompt [system\|plan] [global\|project]` | Create or override the system or Plan-mode prompt |
| `/playbook <name> [args]` | Run a playbook directly |
| `/quit` | Exit OpenMono |

---

## Keyboard shortcuts

| Shortcut | Action |
|----------|--------|
| <kbd>Ctrl</kbd>+<kbd>C</kbd> | Cancel active turn · double-tap to exit |
| <kbd>Ctrl</kbd>+<kbd>U</kbd> | Clear input line |
| <kbd>Ctrl</kbd>+<kbd>W</kbd> | Delete last word |
| <kbd>Ctrl</kbd>+<kbd>P</kbd> | Open command picker |
| <kbd>Tab</kbd> | Autocomplete command or file path |
| <kbd>Esc</kbd> | Cancel active request · dismiss suggestions |
| <kbd>↑</kbd> / <kbd>↓</kbd> | Navigate input history |
| <kbd>PageUp</kbd> / <kbd>PageDown</kbd> | Scroll conversation |

The TUI does not currently read a user keybinding file.

---

## Configuration

Settings are read from `~/.openmono/settings.json` (user-wide) or `.openmono/settings.json` (per project). `openmono config` writes the user-wide file:

```bash
openmono config set llm.endpoint http://localhost:7474
openmono config set llm.model qwen3.8-27b
openmono config get llm.endpoint
```

→ [Full configuration reference](CONFIG.md)
