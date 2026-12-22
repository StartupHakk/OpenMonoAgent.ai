# Which model for my hardware

Harness: OpenMonoAgent.ai

Setup evaluates the rules below from top to bottom. The first match wins.

| Rule | Hardware | Route | Default model |
|---|---|---|---|
| 1 | NVIDIA compute capability below 8.0, two or more GPUs, total VRAM 60 GB or more | GLIMMER_VOLTA_SM70 | Muse Glimmer 1.5 30B |
| 2 | NVIDIA compute capability 8.0 or newer, max GPU VRAM 24 GB or more | GLIMMER_24GB | Muse Glimmer 1.5 30B |
| 3 | AMD gfx1103 APU, 32 GB RAM | GLIMMER_APU_VULKAN | Muse Glimmer 1.5 30B |
| 4 | NVIDIA 8 GB to under 24 GB, compute capability 7.5 or newer | QWEN4_MOE_STRATA | Qwen4-35B-A3B |
| fallback | anything else | FALLBACK | the existing repository default |

A Ryzen 9 7940HS brick has 32 GB RAM, unified with the Radeon 780M iGPU. Linux reports about 28 to 31 GiB on that box. The detector treats that reported range as the 32 GB class.

## Default lineup

- Qwen4-35B-A3B UD-Q4_K_XL on Strata for 8 to 16 GB NVIDIA cards.
- Muse Glimmer 1.5 30B everywhere else that can hold the dense weights: 24 GB and larger NVIDIA cards, two 32 GB Volta GPUs, and 32 GB Ryzen 9 7940HS bricks.

Q4 is the weight ceiling. UD-Q4_K_XL is the top pick. `q8_0` in the recipes below is a KV cache type, not a model quant.

Mistral 5 Nano is not in this lineup. It is held pending Strata v0.2.37 for the post-prefill `<unk>` bug, V100S peer IOMMU faults, and the 48 to 64 GB+ RAM floor for 8 to 16 GB cards.

## Glimmer vision

Muse Glimmer 1.5 30B takes image input. Setup downloads `mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf` (1,664,293,824 bytes, sha256 checked) from the same pinned Hugging Face revision as the weights, and `scripts/glimmer.sh` starts `llama-server` with `--mmproj <models>/mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf`. The pinned llama.cpp commit `f8de65784` includes the Glimmer 1.5 projector support (projector type `muse-glimmer-1.5`). The agent detects image support from the server's `/props` (`modalities.vision`).

Vision is on by default on every Glimmer profile. The projector adds about 1.6 GB of VRAM or shared memory, and each image adds visual tokens (up to 4,096 per image) to the KV cache. Turn it off with `OPENMONO_VISION_ENABLED=0 openmono setup --model=glimmer` or `openmono setup --model=glimmer --vision=off`: setup then skips the projector download, starts the server without `--mmproj`, and writes `OPENMONO_VISION_ENABLED=0` to `docker/.env` and `inference.vision_enabled: false` to `settings.json`. For a one-off start without the projector, run `bash scripts/glimmer.sh serve --no-vision` (or `print-cmd --no-vision`). A Glimmer install made before vision was added recorded `OPENMONO_VISION_ENABLED=0`; it stays text-only until setup runs again or `OPENMONO_VISION_ENABLED=1` is set and the projector is fetched with `bash scripts/glimmer.sh fetch`.

## How Glimmer runs

On Linux, setup serves Muse Glimmer 1.5 30B from the upstream llama.cpp server image in Docker Compose, the same `llama-server` service as the other Docker models: `ghcr.io/ggml-org/llama.cpp:server-vulkan-b13559` on the Radeon 780M, and `ghcr.io/ggml-org/llama.cpp:server-cuda-b13559` on NVIDIA cards. Build b13559 is newer than the validated b13547 and includes DFlash-2 and Glimmer 1.5 vision. The CUDA image is the CUDA 12 build, which keeps Volta (SM70) support; the CUDA 13 images (`server-cuda13`) do not. Setup writes `docker/docker-compose.override.yml` with the profile's command: weights, DFlash-2 drafter, draft depth, context, slots, KV cache type, flash attention, jinja, reasoning effort, and `--mmproj` when vision is on. `openmono start`, `stop`, `restart`, `status`, `logs -f` and `uninstall` manage the container, which restarts with `unless-stopped`. On the two-GPU Volta profile a second container serves GPU 1 on the inference port plus 10.

On macOS, Glimmer keeps the host-native llama-server built for Metal at the pinned commit.

## Why Glimmer is not used on 8 to 16 GB cards

Muse Glimmer 1.5 is a dense model. llama.cpp reports `n_expert = 0`. Every layer has to run on the GPU. The UD-Q4_K_XL weights are 15,686,273,120 bytes. With the DFlash-2 drafter and a 131K q8_0 KV cache, the 24 GB sweep measured 18,037 MiB idle VRAM, which is above a 16 GB card.

Qwen4-35B-A3B activates about 3B parameters per token and can keep experts in system RAM, so an 8 GB card stays useful.

## Qwen4 notes

- UD-IQ4_XS is the fallback when the host cannot hold the UD-Q4_K_XL working set. It was not scored on the 24-task gauntlet in the December 2026 summaries. An earlier IQ4_XS test under a 16 GB RAM limit managed about 7.8 tok/s. Treat 28 GiB or more of reported RAM as the practical floor for the 8 GB tier.
- GSQ-RCO-Q4_K_S is faster and less accurate for coding agents. It is not a default.
- The RL LoRA arm needs llama.cpp `--lora`. Strata has no `--lora` option. Strata without LoRA stays the default on the small NVIDIA cards.

## Ryzen 9 7940HS brick, 32 GB RAM

Primary recipe: llama.cpp Vulkan RADV, `Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf` plus `dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf`, draft depth 7, 32K context, `-fa on`, effort medium. Do not ship plain Vulkan.

Effort low is the latency override. Effort medium was the only setting that passed all 12 Other Accuracy tasks.

Launcher: `bash scripts/qwen4-brick.sh serve` or `bash scripts/glimmer.sh serve`.

### ROCm muse-inference fallback

ROCm muse-inference is a working second engine, not the default. Without a kernel fix it can reset the iGPU. The test bricks reported MES firmware 139. When `/sys/module/amdgpu/parameters/cwsr_enable` is 1 and MES firmware is below 150, OpenMonoAgent.ai refuses to start the ROCm engine.

1. Add `amdgpu.cwsr_enable=0` to `GRUB_CMDLINE_LINUX_DEFAULT`.
2. Run `update-grub`.
3. Reboot.
4. Confirm `cat /sys/module/amdgpu/parameters/cwsr_enable` prints `0`.

MES firmware 150 or newer is expected to remove that workaround. That expectation is untested.

Do not start the ROCm engine while llama.cpp Vulkan is serving on the same iGPU. An MES reset takes both down.

```bash
python3 -m venv venv && ./venv/bin/pip install --no-deps \
  --index-url https://stable.repo.amd.com/rocm/whl-next/ \
  rocm-sdk-core==10.0.0 rocm-sdk-libraries==10.0.0 rocm-sdk-device-gfx1103==10.0.0
./venv/bin/pip install ./muse_inference-0.1.0rc7+rocm10.0-py3-none-manylinux_2_34_x86_64.whl
# wheel: https://github.com/meta-models/muse-inference/releases/tag/v0.1.0rc7
./venv/bin/muse-inference serve --native-device gpu
```

Catalog variant native-int4, DFlash-2 draft 7. Print the same steps with `bash scripts/glimmer.sh rocm-recipe`.

## Volta SM70

muse-inference needs SM80 or newer. Dual V100S boxes use a llama.cpp CUDA build with `CMAKE_CUDA_ARCHITECTURES=70`. The quoted prefill needs `-ub 2048 -b 2048`. Single Volta cards are untested.

Dual Volta starts one replica per GPU. GPU 0 listens on `INFERENCE_PORT` (default 7474). GPU 1 listens on `INFERENCE_PORT+10` (default 7484). Health, status, and `scripts/healthcheck.sh` check both ports. The agent and the Caddy gateway use GPU 0 on `INFERENCE_PORT`. Point a client at GPU 1 only when you want that replica.

24 GB CUDA builds set `CMAKE_CUDA_ARCHITECTURES` from the detected compute capability. The fallback is 86 when the capability is unknown. Ada and Blackwell stay expected, unverified.

## December 2026 matrix

Harness: OpenMonoAgent.ai

| Tier | Tested hardware | Model | Engine | Context | Headline accuracy | Headline speed | Measurement |
|---|---|---|---|---|---|---|---|
| 8 GB NVIDIA | RTX 3070 8 GB, 32 GB RAM | Qwen4-35B-A3B UD-Q4_K_XL | Strata, MTP spec 3 | 64K, 1 slot, int8 KV, effort high | 16 to 17 of 24 official, 20 of 24 regrade | 77 to 80 tok/s decode | directly measured |
| 12 GB and 16 GB NVIDIA | same recipe as 8 GB | Qwen4-35B-A3B UD-Q4_K_XL | Strata | inherited | inherited from 8 GB, unverified | inherited from 8 GB, unverified | inherited from 8 GB, unverified |
| 24 GB NVIDIA SM86 | RTX 3090 Ti 24 GB, 64 GB RAM | Muse Glimmer 1.5 30B UD-Q4_K_XL | llama.cpp CUDA plus DFlash-2 n 15 | 131K, 1 slot, q8_0 KV, effort high | Suite 3 4 of 4, Other Accuracy 36 of 36 | 142.4 tok/s decode | directly measured |
| 24 GB NVIDIA, full gauntlet | same card | Muse Glimmer 1.5 30B native INT4 | muse-inference plus DFlash-2 n 15 | 98K, 1 session, q4 KV | 22 of 24 official, 23 of 24 regrade | 150.6 tok/s mean decode on Other Accuracy | directly measured |
| Ada and Blackwell 24 GB | same recipe as SM86 | Muse Glimmer 1.5 30B | llama.cpp CUDA | same as SM86 | expected, unverified | expected, unverified | expected, unverified |
| 32 GB gfx1103 brick | Ryzen 9 7940HS, Radeon 780M, 32 GB RAM | Muse Glimmer 1.5 30B UD-Q4_K_XL | llama.cpp Vulkan RADV plus DFlash-2 depth 7 | 32K, 1 slot, effort medium | LiveCodeBench 4 of 4, Other Accuracy 12 of 12 | 15.2 tok/s decode on real tasks | directly measured |
| 32 GB brick, second engine | same brick | Muse Glimmer 1.5 30B native INT4 | muse-inference ROCm | not tuned | soak 10 of 10, needle 2 of 2 | 7 to 14 tok/s decode | directly measured, task sweep not run |
| Dual V100S 64 GB | 2 x Tesla V100S PCIe 32 GB | Muse Glimmer 1.5 30B UD-Q4_K_XL | llama.cpp CUDA sm_70 plus DFlash-2 n 3 | 262144, 4 slots per GPU | Phase 1: 19 of 22 completed tasks. Other Accuracy 35 of 36 | 49.0 tok/s single stream, 108.4 tok/s aggregate at 4 slots | directly measured |
| Single Volta | untested | llama.cpp CUDA sm_70 if used | untested | untested | untested | untested | untested |

## Caveats

Harness: OpenMonoAgent.ai. Single run per setup, seed 42 unless noted.

- 8 GB Qwen4: a 1 to 2 task gap is noise. The LoRA comparison covers a 13-task subset only. Only the 8 GB card was measured.
- 24 GB llama.cpp plus DFlash-2 was not run through the full 24-task gauntlet. Its accuracy claim rests on Suite 3 (4 of 4) and Other Accuracy (36 of 36). The full-gauntlet result belongs to muse-inference INT4.
- Brick: one run per configuration. The 12 vs 11 gap is a single task, so medium wins as a tie-break. Only 32K context and recall to 8K tokens were tested. The 24-task agentic gauntlet was not run on this hardware. ROCm coding and accuracy sweeps were not run.
- Dual V100S: Phase 1 was capped and ran without the drafter, so solved-of-completed is not a full 24-task count. The full gauntlet was not rerun with DFlash-2.
