# Models

---

## Model selection

Setup reads your hardware and picks the **best** model the box can run — it does not ask.
Pass `--options` to choose the model, vision and parallel slots yourself; `--model=<name>`
always wins over the hardware gate. In the `--options` menu the **default row (1) is
always the model the gate would have picked** — named with its concrete quant and size
(e.g. `Qwen3.6-35B-A3B (~17.6GB) [CPU]`) — so pressing Enter there installs exactly what
running without `--options` would. The gate is ordered, **first match wins**, and the
VRAM check runs before the system-RAM check — so the same card lands on different rows
depending on how much RAM sits behind it.

### Switching models at runtime

- `/model` lists the models advertised by the active backend and marks the current one.
- `/model refresh` re-queries the backend's `/v1/models` endpoint.
- `/model <name|index>` changes the model name sent to the active provider; it takes
  effect on the next turn.
- `/models` switches the **backend** — the endpoint (and its API key) the session talks
  to — while `/model` only changes the model name on the *active* backend. Full command
  set and config format: [Backends](#backends-multiple-inference-endpoints).

This does not change the provider and does not start a second local model. A llama.cpp
server normally serves one model per process, so in practice the list contains that
model; backends such as Ollama may advertise several.

For multiple sampling configurations, define `model_presets` in `settings.json` and
activate one with `"active": true` or `OPENMONO_MODEL_PRESET` at startup. There is no
runtime preset-switch command yet.

### Linux

December 2026 routing is in [WHICH-MODEL.md](WHICH-MODEL.md). Muse Glimmer 1.5 30B is chosen first on a 24 GB or larger NVIDIA card, two 32 GB Volta GPUs, and a Ryzen 9 7940HS brick with 32 GB RAM. Qwen4-35B-A3B is chosen on 8 to 16 GB NVIDIA cards that match an auto row in `scripts/qwen4-profiles.json`. Rows 2-7 below are the fallback when no Glimmer or Qwen4 row matches (Qwen, Bonsai); row 1 (Flash-Next) is opt-in only. A slow disk skips both Qwen4 and Flash-Next and stays on llama.cpp. Details and the 4 Dec 2026 bench numbers: [Qwen4-35B-A3B](../README.md#qwen4-35b-a3b).

| # | VRAM | System RAM | Model | Engine | Context / KV | Vision |
|---|------|------------|-------|--------|--------------|--------|
| 0 | NVIDIA **8 to 16 GB**, or a CPU without AVX2 | see [Qwen4 rows in detail](#qwen4-rows-in-detail) | **Qwen4-35B-A3B** | Strata 0.2.29 | 32768 to 262144, see below | off |
| 0g | NVIDIA **24 GB+**, or two 32 GB Volta GPUs | any | **Muse Glimmer 1.5 30B UD-Q4_K_XL** plus DFlash-2 | llama.cpp CUDA | 131072 on 24 GB, 262144 on dual Volta | on |
| 0i | AMD **iGPU** (Ryzen 9 7940HS / Radeon 780M), 32 GB RAM | **32 GB** | **Muse Glimmer 1.5 30B UD-Q4_K_XL** plus DFlash-2 | llama.cpp Vulkan RADV | 32768, one slot, effort medium | on |
| 1 | NVIDIA **24 GB+** | **44 GB+** (48 GB-class) | Qwen3.8-Flash-Next (opt-in: `--model=flash-next`) | Strata (CUDA 13) | sized by Strata | on |
| 2 | NVIDIA **24 GB+** | any | Qwen3.8-27B-UD-Q4_K_M | llama.cpp (CUDA) | 196608 / q8_0 | on |
| 3 | NVIDIA **16 GB** | any | Qwen3.8-27B-UD-IQ3_XXS | llama.cpp (CUDA) | 180224 / q4_0 | on |
| 4 | NVIDIA **12 GB** | any | Ternary-Bonsai-2-27B **PQ2_0** | Prism (CUDA) | 98304 / q4_0 | on |
| 5 | AMD **iGPU** (Ryzen 9 7940HS / Radeon 780M) | under 28 GiB | Ternary-Bonsai-2-27B **PQ2_0** | Prism (Vulkan) | 196608 / q8_0 | on |
| 6 | **none** (CPU with AVX2) | 24 GB+ | Qwen3.6-35B-A3B-UD-Q4_K_XL | llama.cpp (CPU) | 196608 / q8_0 | on |
| 7 | NVIDIA **8 GB** | under 28 GiB | Qwen3.6-35B-A3B-UD-Q4_K_XL (the `cpu` tier key) | llama.cpp (CUDA) | 196608 / q4_0 | on |

Row 0 is the Qwen4 ladder in `scripts/qwen4-profiles.json` for 8 to 16 GB NVIDIA cards. RAM bands are reported GiB (a 32 GB box reports about 30). A 12-19 GB card gets a row from 12 GiB, except an RTX 3060 12 GB, which uses Qwen4 only at 12-27 GiB and Inkling 2 Mini otherwise (see below). An 8 GB-class card gets a row from 28 GiB. The 24 GB, 48 GB, 64 GB, 80 GB, two 32 GB GPU, and Radeon 780M Qwen4 rows remain opt-in with `--qwen4-profile`. Rows 0g and 0i are the December 2026 Glimmer defaults. Glimmer loads the `muse-glimmer-1.5` vision projector (`mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf`, about 1.66 GB) with `--mmproj` by default; turn it off with `OPENMONO_VISION_ENABLED=0 openmono setup` or `--vision=off` (see [WHICH-MODEL.md](WHICH-MODEL.md#glimmer-vision)). The rows below are what a box gets when no Glimmer or Qwen4 row matches (or the disk is slow, or the driver is older than CUDA 12).

#### Qwen4 rows in detail

This is the full Qwen4 ladder from `scripts/qwen4-profiles.json`, first match wins. VRAM is the
profile gate in MiB / 1000 (a 24 GB card reports about 24 GB). Speed is measured decode
tok/s, short / code prompts, from the latest run in the profile summary; — = not measured.

| Profile | GPU (VRAM) | RAM GiB | Quant | Server context | Status | Decode tok/s |
|---|---|---|---|---|---|---|
| `2x32gb` | two GPUs, 30 to 36 GB each | any | UD-Q4_K_XL, layer split | 262144 | tested, opt-in only | 232 / 190 |
| `vram80plus` | one, 76 GB+ | any | UD-Q4_K_XL | 262144 | untested, estimated, opt-in only | not measured |
| `vram64` | one, 60 to 75 GB | any | UD-Q4_K_XL | 262144 | untested, estimated, opt-in only | not measured |
| `vram48` | one, 44 to 59 GB | any | UD-Q4_K_XL | 262144 | untested, estimated, opt-in only | not measured |
| `24gb-ram256` | 20 to 43 GB | 192+ | UD-IQ4_XS | 262144 | untested, estimated, opt-in only | not measured |
| `24gb-ram128` | 20 to 43 GB | 112 to 191 | UD-IQ4_XS | 262144 | untested, estimated, opt-in only | not measured |
| `24gb-ram96` | 20 to 43 GB | 80 to 111 | UD-IQ4_XS | 262144 | untested, estimated, opt-in only | not measured |
| `24gb-ram64` | 20 to 43 GB | 56 to 79 | UD-Q4_K_XL | 262144 | tested, opt-in only | 374 / 280 |
| `24gb-ram32` | 20 to 43 GB | 28 to 55 | UD-Q4_K_XL | 262144 | tested (memory cap), opt-in only | 252 code; 204 at 30K |
| `24gb-ram-low` | 20 to 43 GB | under 28 | UD-IQ4_XS | 131072 | untested, estimated, opt-in only | not measured |
| `8gb-ram256` / `128` / `96` / `64` | 7 to 11 GB | 56+ (four bands) | UD-Q4_K_XL | 262144 | untested, estimated | not measured |
| `8gb-ram32` | 7 to 11 GB | 28 to 55 | UD-Q4_K_XL | 65536 | tested | 77 to 80 |
| `12gb-ram32` | 12 to 19 GB, not an RTX 3060 12 GB | 28 to 55 | UD-Q4_K_XL | 65536 | untested, estimated | not measured |
| `12gb-ram64` | 12 to 19 GB, not an RTX 3060 12 GB | 56+ | UD-Q4_K_XL | 262144 | untested, estimated | not measured |
| `12gb-ram16` | 12 to 19 GB | 12 to 27 | UD-IQ4_XS | 32768 | tested (RTX 3060 12 GB) | 44 / 17 |
| `cpu-no-avx2` | none, CPU without AVX2 | any | UD-IQ4_XS (Strata source build) | 65536 | specified | not measured |
| `7940hs-vulkan-iq4` | Radeon 780M iGPU, iGPU (Vulkan) mode | 28+ | UD-IQ4_XS, llama.cpp Vulkan | 131072 | tested, opt-in only (`--qwen4-profile=7940hs-vulkan-iq4`) | 33 code (22 creative) |
| `7940hs-vulkan` | Radeon 780M iGPU, iGPU (Vulkan) mode | 32+ | UD-Q4_K_XL, llama.cpp Vulkan | 65536 | tested, opt-in only (`--qwen4-profile=7940hs-vulkan`) | 28 code (23 creative) |

Notes:

- `24gb-ram32` was measured on a 24 GB card with system memory capped at 28 GiB:
  with the draft layer (MTP) at spec 4, decode at 30K context 204 tok/s (252 on code),
  prefill about 5090 tok/s at 30K.
- `12gb-ram16` was measured on an RTX 3060 12 GB; the other 12–19 GB rows are scaled
  from the 8 GB rows. The RTX 3060 12 GB is excluded from `12gb-ram32` and `12gb-ram64`
  and uses Inkling 2 Mini on Strata 0.2.22 under 12 GiB (32K context) and from 28 GiB
  (64K start, 66 tok/s short decode measured), see [SETUP.md](SETUP.md#rtx-3060-12gb).
- The Radeon 780M Qwen4 rows are opt-in and need the iGPU (Vulkan) mode picked at setup. The December 2026 default on a Ryzen 9 7940HS brick with 32 GB RAM is Muse Glimmer 1.5 30B. Under 28 GiB the iGPU keeps Ternary-Bonsai-2-27B PQ2_0 (row 5 above, 168k as installed with vision on; about 17 to 20 tok/s, see the benchmarks below).
- Cards with 20–23.9 GB use the 24 GB-class Qwen4 rows, but their llama.cpp fallback is
  the 16 GB model (row 3).
- Fallback speeds, when no Qwen4 row matches: Qwen3.8-27B Q4_K_M on 24 GB ~45 to 70,
  Qwen3.8-27B IQ3_XXS on 16 GB ~20 to 42 (earlier published figure), Bonsai PQ2_0 on
  12 GB ~28 to 32; the 8 GB and CPU fallbacks are not measured here (see the CPU table
  below for CPU bandwidth figures). Flash-Next (opt-in) ~80 to 160.

The **Context / KV** column lists the tier preset, which is what setup writes when
vision is turned off. As shipped — with vision on — the encoder's ~1–2 GB of VRAM is
paid for out of the KV budget, so the README tables show the as-installed numbers:
196608 → 172032 (168k) on the 24 GB+ and iGPU rows, and 180224 → 98304 (96k) on the
16 GB row. The 12 GB Bonsai row is already sized for the encoder, so vision costs it
nothing.

Row 1 shows **auto** rather than a number because Strata owns that value: OpenMono
leaves `STRATA_CONTEXT` unset unless you set it, and Strata's installer sizes the
context to the box (its guided setup asks, with a recommended answer per card).
Whatever it picked is the running truth — `openmono status` prints it as `ctx=` from
the server's `max_context`. We do not print a number we did not choose.

Row 1 is opt-in only (`--model=flash-next`, or the `--options` menu): the Flash-Next
weights are ~70 GB and stream from disk, so the card alone is not enough — the box needs
to be 48 GB-class. The gate tests 44 GB rather than 48 because a 48 GB box reports
46–47 GB once firmware and kernel reservations are subtracted. This gate is Flash-Next
only; Qwen4 (row 0) has its own RAM ladder and never needs a 48 GB-class box. Row 2 is
what a 24 GB+ card gets at any RAM size when Qwen4 cannot run (slow disk, a driver older
than CUDA 12, or an unsupported multi-GPU mix). Row 7 is an 8 GB card under 28 GiB: no
Qwen4 row matches and the llama.cpp tier table has no 8 GB key, so it uses the `cpu` key.

A single **12 GB-class** GPU with **16 GB-class RAM** (about 12 to 27 GiB reported) matches the tested Qwen4 row `12gb-ram16` and does not use row 4. Server context is 32768 and the client context is 24576. An RTX 3060 12GB below 12 GiB or at 28 GiB and up uses Inkling 2 Mini on Strata 0.2.22. There `--model=qwen4` is refused (no row matches); `--qwen4-profile=<id>` forces a row, and `--options` or `--model=qwen` keeps the stock pick. The 3060 overclock is opt-in (`OPENMONO_RTX3060_OC=1`). See [SETUP.md](SETUP.md#qwen4-35b-a3b) and [SETUP.md](SETUP.md#rtx-3060-12gb).

Row 3 stays on Qwen3.8-27B: IQ3_XXS (~12 GB) fits a 16 GB card with room for the KV
cache, so there is no reason to fall back to a ternary quant. Row 4 is where Qwen has
no 27B option left — a 12 GB card only fits the 9B model — which is exactly where
PQ2_0 (7.21 GB) buys a real 27B instead. The bucket spans 12 to 15 GB in the detector but
is labelled 12 GB because NVIDIA ships no 13 to 15 GB card. Row 5 uses PQ2_0 rather than the smaller PTQ1_0 because the iGPU is UMA: it addresses system RAM, so the extra ~1.3 GB of weights comes out of the same pool the model already uses. Row 0i takes the iGPU from 28 reported GiB when the iGPU (Vulkan) mode was picked at setup, so row 5 now covers smaller boxes. There the pick is still Bonsai, because the Qwen fallback needs ~20 GB and would not load; setup warns instead of downgrading. Without the Vulkan mode the box uses the CPU rows. Qwen is still selectable on the iGPU row (see below) — there it runs on the 780M through the Vulkan image, not on CPU.
An 8 GB card gets Qwen4 from 28 GiB and row 7 below that.

Bonsai is still *selectable* on the Qwen rows — `--model=bonsai-pq2` works on any
NVIDIA card from 8 GB up and takes that tier's context and KV settings. Auto-select
just prefers a 27B Qwen wherever one fits, which is why 16 GB and 24 GB+ cards no
longer land on a ternary quant. The reverse holds on the iGPU row: `--model=qwen`
(installing with `--options` and picking the Qwen row) gives Qwen3.6-35B-A3B on the
780M via the upstream Vulkan image — a 32 GB 7940HS fits its ~17.6 GB of weights in
the ~28 GB GTT window, just far tighter than Bonsai's 7.2 GB.

### macOS (Apple Silicon, unified memory)

| # | VRAM | System RAM | Model | Engine | Context |
|---|------|------------|-------|--------|---------|
| 1 | unified | **48 GB+** | Qwen3.6-35B-A3B-UD-Q4_K_XL | llama.cpp (Metal) | 196608 |
| 2 | unified | **24–47 GB** | Ternary-Bonsai-2-27B **PQ2_0** | Prism (Metal) | 65536 |
| 3 | unified | **16–23 GB** | Ternary-Bonsai-2-27B **PTQ1_0** | Prism (Metal) | 16384 |

Apple Silicon has no discrete VRAM — weights and KV cache share unified memory — so
the Mac table has one memory column where the Linux table has two. The context column
is discrete per memory size, not a range: 48 GB+ → 196608 preset (172032 as shipped
with vision), 24–47 GB → 65536, 16–23 GB → 16384. Strata is Linux + NVIDIA only, so
high-memory Macs keep the 35B-A3B MoE. In the 24–47 GB range Bonsai wins: at ~7.2 GB
of weights it leaves the headroom unified memory needs, and it beats the 9B dense
model on every agentic-coding benchmark we track. 16–23 GB takes PTQ1_0 (~5.9 GB)
because PQ2_0 would swap-thrash. Every Mac row ships with vision on.

> [!NOTE]
> The 16–23 GB row ships 16384, not the 32768 an uncapped box would allow. Metal will
> not let a process use more than `recommendedMaxWorkingSetSize` (~75% of physical, so
> ~12 GB on a 16 GB box), and the native server always runs q8_0 KV (`--cache-type-k
> q8_0 --cache-type-v q8_0`): PTQ1_0 5.95 GB + mmproj 0.63 GB + 3.45 GB of KV at 32768
> = 10.03 GB, which leaves macOS only ~2 GB of the ~12 GB window. At 16384 the same
> arithmetic gives 8.30 GB and leaves room to breathe — the same 16k the Qwen Metal
> tier already uses at 16 GB. The Linux tiers get more context at this size because
> they can drop KV to q4_0; the macOS tiers carry no `kv` field at all.
>
> The ~8–10 tok/s above was measured on a 16 GB M4 Mac mini **at 32768**, so 32k does
> run there — the margin is tighter than comfortable, not fatal, and 16384 is the safer
> preset rather than a fix for a failure seen in practice. But it is also probably not
> the speed a 16k install gets: the M4's ~122 GB/s of memory bandwidth puts the decode
> floor for 5.95 GB of weights near 20 tok/s, so 8–10 is roughly half the hardware
> ceiling — the signature of memory pressure at 32k, not a bandwidth limit. 16384
> should recover some of that; re-measure before quoting a 16k figure.

> [!NOTE]
> If the Prism image can't be pulled (Linux) or built (macOS), setup falls back to stock
> Qwen rather than failing — so an auto-selected Bonsai box still ends up running. Pick
> Qwen up front with `--model=qwen`.

The two llama.cpp models, for reference:

| | GPU | CPU |
|--|-----|-----|
| **Model** | Qwen3.8-27B-UD-Q4_K_M | Qwen3.6-35B-A3B-UD-Q4_K_XL |
| **Type** | Dense | MoE (Mixture of Experts) |
| **Disk** | ~15.5 GB | ~17.6 GB |
| **VRAM / RAM** | ~23 GB (model + KV cache) | ~20 GB |
| **Context** | 192K tokens | 192K tokens |
| **When** | 24 GB+ VRAM with no Qwen4 row (slow disk, driver older than CUDA 12), or `--model=qwen` | No GPU, or no nvidia runtime |

### Why the llama.cpp models differ between GPU and CPU


Token generation speed is memory-bandwidth bound — the bottleneck is how fast you can read model weights per token, not raw compute.

**GPU (dense 27B):** VRAM bandwidth is ~900 GB/s. Reading 15.5 GB takes ~17 ms → ~60 tok/s. Token generation speed is bandwidth-bound on model size, not on benchmark quality, so this holds for Qwen3.8-27B at the same disk/VRAM footprint as Qwen3.6-27B. Dense models fully utilise GPU parallel execution. Putting the MoE model on a GPU wastes VRAM and doesn't help — sparse routing doesn't parallelise as well as dense matmuls on CUDA.

**CPU (MoE 35B-A3B):** DDR5 RAM bandwidth is ~89 GB/s — 10× slower than VRAM. A dense 27B would read 15.5 GB per token → ~174 ms → ~6 tok/s (unusable). The MoE model activates only ~3B parameters per token, reading ~1.7 GB instead → ~19 ms → **~20 tok/s**. You get near-GPU quality from a 35B-equivalent model at CPU speeds that are actually usable.

Short version: **dense models are fast on GPU, MoE models are fast on CPU.**

### Apple Silicon (Metal)

On macOS the model runs natively against the Metal GPU and unified memory — there's no separate "VRAM vs RAM" split. Bonsai is the default from 16 GB up (table above); the 35B-A3B MoE stays on 48 GB+ Macs.

The 35B-A3B MoE activates only ~3B parameters per token, so on a high-bandwidth Apple Silicon chip it hits the same usable-to-fast range as a Linux GPU while keeping full accuracy.

> [!IMPORTANT]
> The 48 GB+ tier (full-accuracy 35B MoE) is the validated reference configuration. Bonsai on 24–47 GB and 16–23 GB installs and runs by default, but it is the newer Metal path — if a Mac of that size misbehaves, `--model=qwen` puts it back on the older Qwen tiers. 16 GB is the hard floor for native inference; below that, use the agent role with a remote inference box.

---

## Why Qwen3.8 (GPU) / Qwen3.6 (CPU)?

Qwen was chosen because it's the best open-weight model family for agentic coding tasks at consumer hardware sizes — not just in raw benchmark numbers, but in how it handles tool use, multi-step reasoning, and real-world code iteration.

**Qwen3.8-27B (dense)** — the GPU model, our strongest yet. Large jump over Qwen3.6-27B on agentic coding benchmarks (upstream numbers, [full model card](https://huggingface.co/Qwen/Qwen3.8-27B)):
- **Terminal Bench 2.1: 73.0** (vs 63.4 on Qwen3.6-27B) — agentic terminal use
- **SWE-bench Pro: 61.7** (vs 53.5) — agentic coding
- **QwenSWEBench: 79.0** (vs 49.3) — software engineering
- **OSWorld-Verified: 84.3** (vs 63.9) — computer use, relevant if vision/mmproj is enabled
- Fits in 24 GB VRAM quantised, runs at ~60 tok/s — same footprint and bandwidth profile as Qwen3.6-27B
- Native reasoning mode (`/think`) carries over from the Qwen3.x line

**Qwen3.6-35B-A3B (MoE)** — the CPU model:
- **EvalPlus: 71.45** aggregate (HumanEval, MBPP, HumanEval+, MBPP+)
- Only ~3B parameters active per token — makes 35B-class quality achievable at CPU speeds
- Same 192K context as the GPU model

Both models are designed for agentic workflows, not just benchmark numbers — the training emphasises tool calling, code iteration, and multi-turn task completion.

> [!NOTE]
> You're not locked to Qwen. Any GGUF model that fits your hardware can be served by llama.cpp and selected with `llm.model` in `settings.json`. Use `/model <name>` to change the model name sent to the active provider; providers themselves are selected at startup.

---

## Hardware benchmarks

### GPU — Qwen3.8-Flash-Next (Strata)

| Hardware | VRAM / RAM | tok/s | Notes |
|----------|-----------|-------|-------|
| 24 GB+ NVIDIA | on a 48 GB-class box | ~80–160 | Strata streams the ~70 GB weights from disk; the spread is drive speed and how much KV is resident |

### GPU — Qwen3.8-27B-Q4_K_M (192K context)

| Hardware | VRAM | tok/s | Notes |
|----------|------|-------|-------|
| RTX 3090 | 24 GB | ~45–70 | Best price/performance used (~$700–800). Same as Qwen3.6-27B — bandwidth-bound on model size, not benchmark quality |
| RTX 4090 | 24 GB | ~70–100 | ~40% faster, ~2× the cost. Same as Qwen3.6-27B — bandwidth-bound on model size, not benchmark quality |

### GPU — Ternary-Bonsai-2-27B PQ2_0 (Prism)

| Hardware | VRAM | tok/s | Notes |
|----------|------|-------|-------|
| NVIDIA 12 GB tier | 12 GB | ~28–32 | PQ2_0 is ~7.2 GB of weights, so it is bandwidth-comfortable on a 12 GB card — the same card on Qwen would have to run the 9B model |

> [!NOTE]
> The **macOS Bonsai** rows in the policy table above have no measured number yet — that
> Metal path has never been benched on a box we logged. It is configured and supported,
> but we do not publish throughput we have not measured. If you run one, Prism's own
> server log gives a number we can add.

### CPU — Qwen3.6-35B-A3B-UD-Q4_K_XL (192K context)

Token generation is memory-bandwidth bound — **RAM channel count matters as much as CPU speed**.

| Hardware | RAM config | Bandwidth | tok/s |
|----------|------------|-----------|-------|
| NUC 13th-gen i5 | DDR5 5600, dual-channel | ~89 GB/s | ~17 |
| NUC 13th-gen i5 | DDR5 5600, single-channel | ~45 GB/s | ~8.5 |
| Ryzen 9 7940HS | DDR5 5600, dual-channel | ~89 GB/s | ~20 |

> Halving RAM channels halves throughput. Always fill both DIMM slots.

### AMD iGPU (Vulkan): Muse Glimmer 1.5 30B

Harness: OpenMonoAgent.ai

The December 2026 default on a Ryzen 9 7940HS brick with 32 GB RAM is Muse Glimmer 1.5 30B UD-Q4_K_XL plus the DFlash-2 Q4_K_M drafter on llama.cpp Vulkan RADV, draft depth 7, 32K context, flash attention on, effort medium. LiveCodeBench 4 of 4 and Other Accuracy 12 of 12. Decode 15.2 tok/s on real tasks. Caveat: one run per configuration, 32K context only, and the 24-task gauntlet was not run on this hardware.

On Linux, Glimmer runs in the Docker `llama-server` container from `ghcr.io/ggml-org/llama.cpp:server-vulkan-b13559` (NVIDIA profiles use `server-cuda-b13559`, the CUDA 12 image that keeps Volta support). macOS keeps a host-native Metal build. See [Which model for my hardware](WHICH-MODEL.md#how-glimmer-runs).

The previous Qwen4 Vulkan rows remain available with `--qwen4-profile=7940hs-vulkan-iq4` or `--qwen4-profile=7940hs-vulkan`.

ROCm muse-inference is the second engine. See [Which model for my hardware](WHICH-MODEL.md).

### AMD iGPU (Vulkan): Qwen4-35B-A3B (opt-in)

| Hardware | Memory | tok/s | Notes |
|----------|--------|-------|-------|
| Radeon 780M (Ryzen 9 7940HS) | 28 GiB reported | 33–34 code, 22–23 creative; prefill 352 / 310 / 269 at 16K / 32K / 59K | Row `7940hs-vulkan-iq4`: upstream llama.cpp `server-vulkan-b13119`, one slot of 131072 (measured as 2 slots of 65536, the same total KV), q8_0 KV, MTP draft (`--spec-type draft-mtp --spec-draft-n-max 2`), vision off. With the measured 2 slots, 2 concurrent requests ran about 13 tok/s each; minimum MemAvailable 5.85 GiB. Measured and shipped with `--load-mode mmap --lazy-mode on` (this build no longer accepts `--no-mmap`) |
| Radeon 780M (Ryzen 9 7940HS) | 32 GiB+ reported (opt-in) | 28 code, 23 creative | Row `7940hs-vulkan` (`--qwen4-profile=7940hs-vulkan`), UD-Q4_K_XL on the same Docker path and image (`server-vulkan-b13119`): one slot of 65536 (measured as 2 slots on the same 65536 context), f16 KV, MTP draft depth 1 (`--spec-draft-n-max 1`), `--load-mode mmap --lazy-mode on`, vision off; tool calls valid. It needs 32 GiB: at 28 GiB a 32K prefill ran the host out of memory, because the iGPU's GTT memory is not counted by a container memory cap. `scripts/qwen4-brick.sh` is now the Glimmer Vulkan launcher for the 32 GB brick default. |

### AMD iGPU (Vulkan): Ternary-Bonsai-2-27B PQ2_0

| Hardware | Memory | tok/s | Notes |
|----------|--------|-------|-------|
| Radeon 780M (Ryzen 9 7940HS) | under 28 GiB reported (or `--model=bonsai-pq2`), DDR5 5600, dual-channel, UMA | ~17 to 20 | The iGPU addresses system RAM over UMA, so throughput tracks the same DDR5 bandwidth as the CPU row above |

### Apple Silicon (Metal)

Apple Silicon's unified memory has far higher bandwidth than a desktop CPU's DDR5, so the 35B-A3B MoE that runs at ~20 tok/s on a NUC reaches GPU-class speeds on a high-memory Mac.

| Hardware | Unified memory | Model | Context (vision on) | tok/s | Status |
|----------|----------------|-------|---------------------|-------|--------|
| M5 Pro | 64 GB | Qwen3.6-35B-A3B-UD-Q4_K_XL (full) | 192k (168k) | ~45–48 | ✅ Recommended / tested |
| M-series | 24–47 GB | Ternary-Bonsai-2-27B PQ2_0 | 64k | not benched | Default; Metal path newer than 48 GB+ |
| M-series | 16–23 GB | Ternary-Bonsai-2-27B PTQ1_0 | 16k | ~8–10 | ✅ Tested (16 GB Mac mini, measured at 32k); 16k is the shipped preset — sized for Metal's ~75% working-set cap, see below |

> [!IMPORTANT]
> 48 GB+ unified memory is the recommended, tested configuration — full-accuracy 35B model at the full 192k context. Below that, setup defaults to Bonsai (PQ2_0 from 24 GB, PTQ1_0 from 16 GB) instead of the old 9B fallback; it is the newer Metal path, so `--model=qwen` is the escape hatch if a smaller Mac misbehaves. Below 16 GB, native inference doesn't install at all — use the agent role with a remote inference box.

### What the speeds feel like

| Speed | Experience |
|-------|------------|
| ~6 tok/s | Unusable for agentic work |
| ~8–10 tok/s | Slow but usable — every tool round-trip is a visible pause |
| ~17–20 tok/s | Usable — you notice the wait on long tool chains |
| ~50–70 tok/s | Feels like a fast cloud API |

For agentic coding tasks the agent typically makes many short tool calls with brief LLM turns between them, so sustained tok/s matters less than it does for long prose generation. 20 tok/s is workable, and so is ~10 — a 16 GB Mac mini running Bonsai PTQ1_0 sits right there and still completes agentic runs.

---

## Reasoning mode (`/think`)

Qwen has a native reasoning mode that makes the model think step-by-step before responding. Toggle it with `/think`.

### How it works

When enabled, the model emits a hidden `reasoning_content` stream alongside its response. You see it in the **thinking panel** as a collapsible block:

```
◈ Thinking [312 tok]
```

The block collapses automatically once the model starts its visible response. There is currently no keybinding to expand or collapse it manually.

### What the agent changes when thinking is on

| Parameter | Normal | Thinking |
|-----------|--------|----------|
| Temperature | 0.7 (Qwen preset) | **0.6** (Qwen3.x) / **1.0** (Qwen3.8) |
| Top-P | 0.8 | **0.95** |
| Presence penalty | 1.5 | **0.0** |
| `enable_thinking` | — | **true** |

Qwen3.x uses a lower thinking temperature (0.6) for consistency; Qwen3.8 uses 1.0. Zero presence penalty lets the model repeat terms as needed without being penalised — important for logical chains that revisit the same concepts.

Qwen4 does not switch sampler when thinking is on. Any model name containing `qwen4` or `qwen-4` (including GGUF filenames such as `Qwen4-35B-A3B-UD-Q4_K_XL` and `...-IQ4_XS`, on llama.cpp, Strata, or another OpenAI-compatible backend) defaults to temperature 0, top_p 1, `reasoning_effort` high, 8192 tokens per turn, and 30 agent turns. A quant string on its own does not match. A value you set in settings, the environment, or the CLI wins. There is no separate single-shot or hard-reasoning mode; `/think` stays inside this loop.

### When to use it

| Task | Thinking? |
|------|-----------|
| Simple file edits, grep, quick lookups | Off — faster, no benefit |
| Debugging a subtle logic error | **On** |
| Refactoring with many interdependencies | **On** |
| Architecture planning, blast-radius analysis | **On** |
| Mechanical code generation (boilerplate) | Off |

### Cost of thinking

Thinking tokens consume context window. On the GPU model (192K) this is rarely a constraint. On the CPU model (192K) a deep reasoning chain can consume 4–8K tokens of context before the first visible word — factor this in for long sessions.

There is no configurable thinking budget cap in the current build. If context pressure becomes an issue during a thinking-heavy session, run `/compact` to free space.

---

## Sampling parameters (Qwen preset)

The defaults are tuned for Qwen3's training distribution:

| Parameter | Value | Effect |
|-----------|-------|--------|
| Temperature | 0.7 | Balanced creativity vs determinism |
| Top-P | 0.8 | Nucleus sampling — cuts low-probability tail |
| Top-K | 20 | Hard cap on token candidates |
| Presence penalty | 1.5 | Discourages repetition |
| Min-P | 0.0 | Disabled |
| Repetition penalty | 1.0 | Neutral |

Override any of these in `settings.json` under `llm.*` or per-model under `model_presets.qwen`.

---

## Context window and parallel users

The KV cache for the full context is allocated at startup. On llama.cpp, `--parallel N` splits it equally across slots (unless `LLAMA_KV_UNIFIED=1`, where all slots share one pool on demand):

| Mode | Context | Per-user context |
|------|---------|-----------------|
| GPU, `--parallel 1` (default) | 192K | **192K** |
| GPU, `--parallel 2` | 192K | **96K each** |
| CPU, `--parallel 1` (default) | 192K | **192K** |

For a single-user setup (typical), keep `--parallel 1` to maximise context. To add users, edit `docker/docker-compose.override.yml`.

Strata is different: every slot keeps its own K/V for the whole context, so
adding slots does not shorten anyone's window (see [STRATA.md](STRATA.md)).

What the agent reads: `/props` `default_generation_settings.n_ctx` (already the
per-slot value on llama.cpp — never multiplied by `total_slots`), `/props`
`n_ctx`, `/slots` `n_ctx`, and Strata's `/health` `max_context`. A backend in
`backends.json` may carry `"context_size"` as a fallback for servers that
report nothing. See [CONFIG.md](CONFIG.md#context-window-per-session).

The optional llama-server knobs `LLAMA_SPEC_TYPE`, `LLAMA_CACHE_RAM`,
`LLAMA_CTX_CHECKPOINTS`, `LLAMA_CHECKPOINT_MIN_STEP` and `LLAMA_KV_UNIFIED` are
only written into the generated compose file when the image's llama.cpp build
supports them (b11723+ for `--spec-type`, b10969+ for the others). Stock images
carry the build in their tag; for the Prism fork the upstream base build is
`prism_upstream_build` in `versions.json` — while it is `unknown`, those knobs
are skipped with a warning instead of stopping the server.

---

## Backends (multiple inference endpoints)

A **backend** is a named inference endpoint (e.g. your local llama.cpp server, a remote relay,
Ollama, OpenAI). You can configure several and switch between them **at runtime, per session,
without restarting the agent.**

Backends live in `~/.openmono/backends.json` (0600). API keys live in `~/.openmono/backend-secrets.json` (0600) and are not written to `backends.json`. **Which backend is the default is a flag
on the entry itself** — exactly one entry carries `"default": true`, and that is what a new
session starts on; every other entry is reachable via `/models`. If no entry is flagged, the
legacy `_default_backend` pointer, then a lone entry, is used. (`default` is also accepted as an alias for
the flagged default; an older seeded entry literally named `default` is merged or renamed by the
one-time migration, see [`CONFIG.md`](CONFIG.md#one-connection-model).)

### Config file format

```jsonc
{
  "default": {
    "name": "default",
    "endpoint": "http://relay.example:10422",   // OpenAI-compatible endpoint
    "default_model": "Qwen3.8-27B-UD-Q4_K_M",  // model used when switching to this backend
    "provider_type": "openai-compat",           // only "openai-compat" is supported
    "is_local": false
  },
  "local": {
    "name": "local",
    "endpoint": "http://localhost:7474",
    "default_model": "Ternary-Bonsai-2-27B-PQ2_0",
    "is_local": true,
    "default": true                              // flag on any entry makes it the
                                                 // default for NEW sessions
  },
  "remote-gpu": {
    "name": "remote-gpu",
    "nickname": "remote-gpu",                     // optional display name shown in menus
    "endpoint": "http://relay.example:10070",
    "default_model": "qwen3.8-flash-next-iq3_s"
  }
}
```

| Field | Required | Notes |
|-------|----------|-------|
| `name` | yes | Stable registry key. Switching uses this name (or the nickname). |
| `endpoint` | yes | OpenAI-compatible base URL. |
| `nickname` | no | Human-friendly label; menus show `[nickname] <model>`. Falls back to `name` when absent. |
| `default_model` | no | Model adopted when you switch to this backend. Leave unset and the backend's own `/v1/models` response is the truth. |
| `is_local` | no | `true` for on-box servers (endpoint reachable via loopback on the host). A key is still required whenever the server enforces one. |
| `default` | no | `true` marks this entry as the default backend new sessions start on. Only one entry should carry it; the first one wins. Written by the extension's "make default" control or `openmono config backends set-default`. |
| `api_key` | no | Not stored in this file. `openmono config backends set-key` / `--key-file` / `--key-stdin` and the ACP create endpoint write it to `backend-secrets.json` (0600). A legacy `api_key` left in `backends.json` is moved there the next time the agent loads the file. |

### Runtime commands (TUI / terminal)

| Command | What it does |
|---------|--------------|
| `/models` | Interactive backend menu. Probes every backend's `/v1/models` (5 s timeout, in parallel); unreachable ones render as **`offline`** instead of a model name. Select with 1–9 or ↑/↓ + Enter. |
| `/models list` | Non-interactive listing, same offline annotation. |
| `/models set NAME` | Switch the current session to `NAME` (name or nickname). Takes effect on the next message. |
| `/models NAME` | Shorthand for `set`. |
| `/models add` | Wizard: name, endpoint, API key (masked), default model, nickname, web gateway and its key (masked), then confirm. Saved to `backends.json` (key in `backend-secrets.json`, 0600) — the same writer as `openmono config backends add`. A single **Ctrl+C** at any step cancels, saves nothing and returns to the TUI. |
| `/models add NAME endpoint [--model=X] [--nickname=N] [--web-gateway=URL]` | One-line add; prompts for the key with a masked prompt and saves like the wizard. |
| `/models edit NAME` | Wizard over a saved backend's fields (Enter keeps a value, `-` clears it); saves only what changed, like `openmono config backends set`. Ctrl+C cancels without saving. |
| `/models remove NAME` | Delete a saved backend from `backends.json` and its keys from `backend-secrets.json` (same writer as `openmono config backends remove`), then from the running registry. |
| `/models gateway NAME URL\|none` | Set (masked prompt for its key; Ctrl+C cancels, saves nothing) or clear a saved backend's web gateway; saved like `openmono config backends set --web-gateway`. |

Switching is **session-scoped**: other sessions keep their own backend. The active backend's
default model is adopted automatically (you can still override the model name with `/model`).

### Non-interactive CLI (scripts, setup)

Runs on the **host** via the `openmono` launcher (pure bash + jq) — the same
commands exist inside the sandbox container's agent binary, but you do not need
one; both paths edit the identical shared file.

```
openmono config backends list
openmono config backends add <name> --endpoint <url> [--model <m>] [--nickname <n>] [--key-file <path> | --key-stdin] [--local true|false]
openmono config backends remove <name>
openmono config backends set-default <name>   # make it the default for new sessions
openmono config backends set-key <name> --key-file <path>   # or --key-stdin; set-key <name> "" clears
```

With `--model` omitted, `add` probes `<endpoint>/v1/models`: a **single** advertised model is
stored as `default_model` automatically (which is the normal llama.cpp / llama-swap-per-port
case); a multi-model server or an unreachable endpoint leaves it blank and the Models tab shows
the backend until it is reachable. `is_local` is derived from the endpoint host (loopback,
`localhost`, `host.docker.internal` → local, no key required); `--local false` overrides.

Writes definitions to `~/.openmono/backends.json` (0600) and API keys to
`~/.openmono/backend-secrets.json` (0600) — useful for provisioning relays from
setup scripts. The host `~/.openmono` directory is bind-mounted into the sandbox container,
so host and container commands operate on the same files.

#### Where each door lives, and what it persists

| Door | Runs on | Writes `backends.json`? | Visible to a running agent when |
|------|---------|--------------------------|--------------------------------|
| `openmono config backends …` (launcher) | host (bash + jq) | yes, immediately | the ACP server reloads on its next `/backends` or `/models` read; TUI sees it at next start |
| `openmono config backends …` (container agent binary) | inside the container | yes, immediately | same file, same reload behavior |
| TUI `/models add`, `/models edit` | inside the running agent | yes, on confirm (same writer as `config backends add/set`) | immediately (same process) |
| VS Code / Cursor extension | host, via the agent's ACP HTTP API | yes (`SaveToFile` on create) | immediately (same process) |
| `openmono config set llm.endpoint\|model\|context_size\|api_key …` | host (launcher) or container binary | yes: edits the default backend (same writer as `config backends set`) | the ACP server reloads on its next read; TUI at next start |


`openmono config set llm.endpoint <url>` / `llm.model` / `llm.context_size` /
`openmono config set llm.api_key --key-stdin` are the same operation as
`openmono config backends set <default-backend> …`: they edit the **flagged default backend** in
`backends.json` (key in `backend-secrets.json`). With no backend yet, the first one creates it
(`local` for a loopback endpoint, else `relay-<port>`). `settings.json` keeps only a compatibility
copy of `llm.endpoint` / `llm.model` for older images. Other backends are never touched by
`config set llm.*`; use `config backends add` / `set` for them.

A backend with `"managed": "local"` is this machine's own inference server; the installers and
`openmono upgrade` keep its endpoint and key in step (one key per server, never rotated by a
re-install) without changing which backend is the default.

### Two-level model selection

A backend is a *server*; a model is what the server serves. The two commands map to that:

- `/models` — pick the **server** (endpoint + its key)
- `/model` — pick the **model** the active server serves (`/model refresh` re-queries it)

Most relays serve exactly one model, so `/models` is usually all you need.

### Container networking

When the agent runs in its sandbox container, `localhost` is the container — not the host.
Loopback endpoints on backends marked `is_local` are therefore rewritten in-memory to
`host.docker.internal` (e.g. `http://localhost:7474` → `http://host.docker.internal:7474`).
`backends.json` itself is never modified, so the same file works on-box and in-container.

### ACP HTTP API (for the VS Code / Cursor extension)

The ACP server (the same process the extension talks to) exposes the full backend surface, so
the extension can list, create, remove, and switch backends — including by nickname:

| Method & path | Purpose | Body / response |
|---------------|---------|-----------------|
| `GET /api/v1/backends` | List backends | `{ backends: [{ name, endpoint, nickname, default_model, provider_type, is_local, has_key }] }` — keys are never exposed. |
| `POST /api/v1/backends` | Create/update a backend | `{ name, endpoint, default_model?, nickname?, provider_type?, is_local?, api_key? }` → `{ ok, name, endpoint, has_key }`. `api_key` is stored in `backend-secrets.json`, not `backends.json`, and is not returned. |
| `DELETE /api/v1/backends/{name}` | Remove a backend | 204 / 404. |
| `PUT /api/v1/backends/{name}/default` | Make a backend the default for new sessions | optional `{ "model": "..." }` → `{ ok, default_backend, default_model }`. 404 unknown backend. |
| `POST /api/v1/sessions/{id}/backend` | Switch a session's backend | `{ backend, api_key? }` — `backend` is a name **or nickname** → `{ ok, backend, model, has_key }`. 404 unknown session, 400 unknown backend, `ok: false, error: "no_api_key"` when a remote backend has no key. |

Notes for the extension:

- `POST /api/v1/sessions` accepts a `backend` field to start a session on a specific backend.
- `GET /api/v1/sessions/{id}` returns `active_backend`.
- The menu's **offline** annotation is computed client-side by probing `/v1/models` (5 s
timeout per backend, in parallel); the extension can do the same to badge dead relays.
- `has_key` is advisory: a key in `backend-secrets.json` loads at startup. A legacy
  `api_key` in `backends.json` is moved into that file on load. A key supplied via
  `POST /api/v1/backends` is persisted to the secrets file.
- Every ACP request needs `Authorization: Bearer` with the container's current token (see [SETUP](SETUP.md#vs-code--cursor-extension)).
  `POST` / `PUT` / `PATCH` / `DELETE` also need `Content-Type: application/json`.

### Key handling

- Keys are kept **in memory** while the process runs and persisted to
  `~/.openmono/backend-secrets.json` (0600). `backends.json` does not contain them.
- `/models add` and `/models edit` read keys only from a masked prompt and persist them to
  `backend-secrets.json`; they never appear on a command line, in logs or in the transcript.
  The key prompt shown by `/models set` for a backend with no stored key keeps that key in
  memory for the session only.
- Keys are never logged and never returned by `GET /api/v1/backends` (only `has_key`).

---

## Using cloud models instead

> [!CAUTION]
> Cloud providers (OpenAI, Anthropic, Ollama) are WIP and untested. Local llama.cpp and Strata are the fully supported backends.

Providers are selected at agent startup. To use a cloud provider, configure it in `settings.json` and restart the agent:

```jsonc
{
  "providers": {
    "anthropic": { "api_key": "sk-ant-...", "model": "claude-sonnet-4-20250514", "active": true }
  }
}
```

The local llama-server keeps running in the background. To switch back, mark the local provider active in `settings.json` and restart the agent; `/model` then selects the model name served by that backend.

---

## Credits & resources

**Qwen** is built by [Alibaba](https://qwenlm.github.io/). OpenMono bundles quantized GGUF versions from [Unsloth](https://github.com/unslothai/unsloth) for optimal consumer hardware performance.

### Model repositories

| Model | Type | Repo |
|-------|------|------|
| **Qwen3.8-27B-Q4_K_M** | Dense (GPU) | [unsloth/Qwen3.8-27B-GGUF](https://huggingface.co/unsloth/Qwen3.8-27B-GGUF) |
| **Qwen3.6-35B-A3B-UD-Q4_K_XL** | MoE (CPU) | [unsloth/Qwen3.6-35B-A3B-GGUF](https://huggingface.co/unsloth/Qwen3.6-35B-A3B-GGUF) |

### Technical references

- [Qwen3.8-27B Model Card](https://huggingface.co/Qwen/Qwen3.8-27B) — architecture, benchmarks, release notes
- [Qwen on HuggingFace](https://huggingface.co/Qwen) — all Qwen model releases and documentation
