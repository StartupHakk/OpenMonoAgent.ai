#!/usr/bin/env python3
"""Hardware-tier detector for OpenMonoAgent.ai local LLM routing.

Rules are evaluated top to bottom. The first match wins.

  1. NVIDIA compute capability below 8.0, two or more GPUs, total VRAM >= 60 GB
     -> GLIMMER_VOLTA_SM70
  2. NVIDIA compute capability >= 8.0 and max GPU VRAM >= 24 GB
     -> GLIMMER_24GB
  3. AMD gfx1103 APU with 32 GB class system RAM
     -> GLIMMER_APU_VULKAN
  4. NVIDIA 8 GB to under 24 GB and compute capability >= 7.5
     -> QWEN4_MOE_STRATA
  fallback: keep the repository default for that machine
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
DEFAULT_PROFILES = ROOT / "glimmer-profiles.json"

ROUTE_VOLTA = "GLIMMER_VOLTA_SM70"
ROUTE_24GB = "GLIMMER_24GB"
ROUTE_APU = "GLIMMER_APU_VULKAN"
ROUTE_QWEN4 = "QWEN4_MOE_STRATA"
ROUTE_FALLBACK = "FALLBACK"

# A 32 GB box reports about 28 to 31 GiB of MemTotal. The repo RAM ladder
# treats 28 reported GiB as the 32 GB class floor.
RAM_32GB_CLASS_GIB = 28

# Live 24 GB cards report a little under 24576 MiB (an RTX 3090 Ti reports
# 24564 MiB). The repo 24 GB class floor is 20000 MiB.
VRAM_24GB_CLASS_MIB = 20000
VRAM_8GB_CLASS_MIB = 7000

# Profile ids reused from the existing Qwen4 table where the hardware class
# already had a name, plus new Glimmer ids for the December 2026 recipes.
PROFILE_FOR_ROUTE = {
    ROUTE_VOLTA: "2x32gb",
    ROUTE_24GB: "24gb-glimmer",
    ROUTE_APU: "7940hs-vulkan",
    ROUTE_QWEN4: "qwen4-moe-strata",
    ROUTE_FALLBACK: "fallback",
}


def _float(value, default=0.0) -> float:
    try:
        return float(value)
    except (TypeError, ValueError):
        return default


def vram_mib(gpu: dict) -> int:
    mib = gpu.get("vram_mib")
    if mib not in (None, ""):
        return int(_float(mib))
    if gpu.get("vram_gb") not in (None, ""):
        return int(round(_float(gpu.get("vram_gb")) * 1024.0))
    return 0


def vram_gb(gpu: dict) -> float:
    if gpu.get("vram_gb") not in (None, ""):
        return _float(gpu.get("vram_gb"))
    mib = gpu.get("vram_mib")
    if mib not in (None, ""):
        return _float(mib) / 1024.0
    return 0.0


def cuda_arch_code(cap: float | None, fallback: str = "86") -> str:
    """CMAKE_CUDA_ARCHITECTURES value from compute capability. 8.6 -> 86."""
    if cap is None or cap < 0:
        return fallback
    major = int(cap)
    minor = int(round((float(cap) - major) * 10.0))
    if minor >= 10:
        major += 1
        minor = 0
    return f"{major}{minor}"


def compute_capability(gpu: dict) -> float | None:
    raw = gpu.get("compute_capability", gpu.get("compute_cap"))
    if raw in (None, ""):
        return None
    text = str(raw).strip().lower().replace("sm_", "").replace("sm", "")
    if text.isdigit() and len(text) >= 2:
        return _float(text[0] + "." + text[1:])
    return _float(text, default=-1.0) if text else None


def gfx_id(hw: dict, gpu: dict | None = None) -> str:
    for source in (gpu or {}, hw):
        for key in ("gfx", "gfx_id", "amd_gfx"):
            value = str(source.get(key) or "").strip().lower()
            if value:
                return value
    name = str((gpu or {}).get("name") or hw.get("gpu_name") or "").lower()
    if "780m" in name or "gfx1103" in name or hw.get("amd_igpu"):
        return "gfx1103"
    return ""


def vendor_of(hw: dict, gpu: dict) -> str:
    raw = str(gpu.get("vendor") or hw.get("vendor") or "").strip().upper()
    if raw in ("NVIDIA", "AMD"):
        return raw
    name = str(gpu.get("name") or "").lower()
    if "nvidia" in name or "geforce" in name or "tesla" in name or "quadro" in name or "rtx" in name:
        return "NVIDIA"
    if "amd" in name or "radeon" in name or "gfx" in name:
        return "AMD"
    if gpu.get("compute_cap") or gpu.get("compute_capability"):
        return "NVIDIA"
    if hw.get("amd_igpu"):
        return "AMD"
    return raw


def normalize_gpus(hw: dict) -> list[dict]:
    rows = []
    for index, gpu in enumerate(hw.get("gpus") or []):
        row = dict(gpu)
        row["index"] = int(gpu.get("index", index))
        row["vram_mib"] = vram_mib(gpu)
        row["vram_gb"] = vram_gb(gpu)
        row["vendor"] = vendor_of(hw, gpu)
        cap = compute_capability(gpu)
        if cap is not None and cap >= 0:
            row["compute_capability"] = cap
        gfx = gfx_id(hw, gpu)
        if gfx:
            row["gfx"] = gfx
        rows.append(row)
    if not rows and hw.get("amd_igpu"):
        rows.append({
            "index": 0,
            "name": str(hw.get("gpu_name") or "AMD Radeon 780M"),
            "vendor": "AMD",
            "vram_gb": _float(hw.get("system_ram_gb") or hw.get("ram_gib") or 0),
            "gfx": gfx_id(hw) or "gfx1103",
            "is_apu": True,
        })
    return rows


def system_ram_gb(hw: dict) -> float:
    if hw.get("system_ram_gb") not in (None, ""):
        return _float(hw.get("system_ram_gb"))
    return _float(hw.get("ram_gib"))


def is_apu(hw: dict, gpus: list[dict]) -> bool:
    if hw.get("is_apu") is True:
        return True
    if hw.get("amd_igpu") is True:
        return True
    return any(bool(g.get("is_apu")) for g in gpus)


def ram_meets_32gb_class(hw: dict) -> bool:
    """True for a marketed 32 GB brick.

    The detector accepts either an explicit 32 GB figure or the reported GiB
    floor the rest of the repo already uses (28 GiB).
    """
    marketed = hw.get("system_ram_gb")
    reported = hw.get("ram_gib")
    if marketed not in (None, "") and _float(marketed) >= 32:
        return True
    if reported not in (None, "") and _float(reported) >= RAM_32GB_CLASS_GIB:
        return True
    if marketed not in (None, "") and _float(marketed) >= RAM_32GB_CLASS_GIB:
        return True
    return False


def nvidia_gpus(gpus: list[dict]) -> list[dict]:
    return [g for g in gpus if g.get("vendor") == "NVIDIA"]


def amd_gpus(gpus: list[dict]) -> list[dict]:
    return [g for g in gpus if g.get("vendor") == "AMD"]


def min_compute(gpus: list[dict]) -> float | None:
    caps = [g.get("compute_capability") for g in gpus if g.get("compute_capability") is not None]
    if not caps:
        return None
    return min(float(c) for c in caps)


def max_vram(gpus: list[dict]) -> float:
    if not gpus:
        return 0.0
    return max(float(g.get("vram_gb") or 0) for g in gpus)


def max_vram_mib(gpus: list[dict]) -> int:
    if not gpus:
        return 0
    return max(int(g.get("vram_mib") or vram_mib(g)) for g in gpus)


def is_24gb_class(gpus: list[dict]) -> bool:
    return max_vram_mib(gpus) >= VRAM_24GB_CLASS_MIB


def total_vram(gpus: list[dict]) -> float:
    return sum(float(g.get("vram_gb") or 0) for g in gpus)


def muse_inference_allowed(hw: dict) -> bool:
    """muse-inference needs SM80 or newer. Volta, unknown CC, and CC below 8.0 are refused."""
    gpus = nvidia_gpus(normalize_gpus(hw))
    if not gpus:
        return True
    cap = min_compute(gpus)
    if cap is None:
        return False
    return cap >= 8.0


def detect(hw: dict) -> dict:
    gpus = normalize_gpus(hw)
    nvidia = nvidia_gpus(gpus)
    amd = amd_gpus(gpus)
    ram = system_ram_gb(hw)
    apu = is_apu(hw, gpus)
    notes: list[str] = []
    route = ROUTE_FALLBACK
    status = "fallback"
    measured = "fallback"

    # Rule 1: Volta multi-GPU 64 GB class.
    if nvidia:
        cap = min_compute(nvidia)
        if cap is not None and cap < 8.0 and len(nvidia) >= 2 and total_vram(nvidia) >= 60:
            route = ROUTE_VOLTA
            status = "tested"
            measured = "directly measured"
            notes.append("Volta SM70: llama.cpp CUDA sm_70 only. muse-inference is refused (needs SM80).")
        elif cap is not None and cap < 7.5 and len(nvidia) == 1:
            notes.append("Single Volta GPU is untested. Fallback keeps the existing default.")
        elif cap is not None and 7.5 <= cap < 8.0:
            notes.append("Turing is untested on the Glimmer recipes.")
        elif cap is None:
            notes.append("NVIDIA compute capability is unknown. GLIMMER_24GB and muse-inference are refused.")

    # Rule 2: 24 GB class NVIDIA, Ampere or newer. Unknown CC is not Ampere.
    if route == ROUTE_FALLBACK and nvidia:
        cap = min_compute(nvidia)
        if cap is not None and cap >= 8.0 and is_24gb_class(nvidia):
            route = ROUTE_24GB
            # Only SM86 (RTX 3090 Ti class) was measured.
            if abs(cap - 8.6) < 0.05:
                status = "tested"
                measured = "directly measured"
            else:
                status = "expected, unverified"
                measured = "expected, unverified"
                notes.append("Ada and Blackwell use the 24 GB recipe and are expected, unverified.")

    # Rule 3: AMD gfx1103 APU brick with 32 GB RAM.
    if route == ROUTE_FALLBACK and (amd or apu):
        gfx = ""
        for gpu in amd or gpus:
            gfx = gfx_id(hw, gpu) or gfx
        if not gfx:
            gfx = gfx_id(hw)
        if gfx == "gfx1103" and apu and ram_meets_32gb_class(hw):
            route = ROUTE_APU
            status = "tested"
            measured = "directly measured"
            notes.append("Ryzen 9 7940HS brick with 32 GB RAM. Primary engine is llama.cpp Vulkan RADV plus DFlash-2.")

    # Rule 4: small NVIDIA cards, 8 GB to under 24 GB.
    if route == ROUTE_FALLBACK and nvidia:
        cap = min_compute(nvidia)
        vmax = max_vram(nvidia)
        vmax_mib = max_vram_mib(nvidia)
        if vmax_mib >= VRAM_8GB_CLASS_MIB and vmax_mib < VRAM_24GB_CLASS_MIB and (cap is None or cap >= 7.5):
            route = ROUTE_QWEN4
            if abs(vmax - 8) < 0.6:
                status = "tested"
                measured = "directly measured"
            else:
                status = "inherited from 8 GB, unverified"
                measured = "inherited from 8 GB, unverified"
                notes.append("12 GB and 16 GB use the 8 GB Qwen4 recipe with Strata automatic expert cache sizing.")

    profile_id = PROFILE_FOR_ROUTE[route]
    if route == ROUTE_24GB:
        # Keep the existing RAM band name when the caller wants a Qwen4 override,
        # but the auto Glimmer profile is 24gb-glimmer.
        profile_id = "24gb-glimmer"
    if route == ROUTE_APU:
        profile_id = "7940hs-vulkan"

    use_glimmer = route in (ROUTE_VOLTA, ROUTE_24GB, ROUTE_APU)
    use_qwen4 = route == ROUTE_QWEN4
    cap = min_compute(nvidia) if nvidia else None
    if route == ROUTE_VOLTA:
        cuda_arch = "70"
    elif route == ROUTE_24GB:
        cuda_arch = cuda_arch_code(cap, fallback="86")
    else:
        cuda_arch = ""
    return {
        "route": route,
        "profile_id": profile_id,
        "status": status,
        "measured": measured,
        "use_glimmer": use_glimmer,
        "use_qwen4": use_qwen4,
        "muse_inference_allowed": muse_inference_allowed(hw),
        "gpu_count": len(gpus),
        "nvidia_count": len(nvidia),
        "max_vram_gb": max_vram(nvidia or gpus),
        "max_vram_mib": max_vram_mib(nvidia or gpus),
        "total_vram_gb": total_vram(nvidia or gpus),
        "system_ram_gb": ram,
        "is_apu": apu,
        "compute_capability": cap,
        "cuda_arch": cuda_arch,
        "notes": notes,
        "hardware": hw,
        "gpus": gpus,
    }


def load_profiles(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def attach_profile(decision: dict, table: dict) -> dict:
    profiles = {p.get("id"): p for p in table.get("profiles") or []}
    profile = profiles.get(decision["profile_id"])
    if profile:
        decision["profile"] = profile
        decision["model_name"] = profile.get("model_name") or table.get("model_name")
        decision["engine"] = profile.get("engine")
        decision["server"] = profile.get("server")
        decision["client"] = profile.get("client") or table.get("client")
    decision["llama_cpp_commit"] = table.get("llama_cpp_commit")
    decision["artifacts"] = table.get("artifacts")
    return decision


def shell_assignments(decision: dict) -> str:
    import shlex

    lines = [
        f"TIER_ROUTE={shlex.quote(str(decision.get('route') or ''))}",
        f"TIER_PROFILE={shlex.quote(str(decision.get('profile_id') or ''))}",
        f"TIER_STATUS={shlex.quote(str(decision.get('status') or ''))}",
        f"TIER_MEASURED={shlex.quote(str(decision.get('measured') or ''))}",
        f"CAN_GLIMMER={'1' if decision.get('use_glimmer') else '0'}",
        f"TIER_USE_QWEN4={'1' if decision.get('use_qwen4') else '0'}",
        f"MUSE_INFERENCE_ALLOWED={'1' if decision.get('muse_inference_allowed') else '0'}",
        f"TIER_CUDA_ARCH={shlex.quote(str(decision.get('cuda_arch') or ''))}",
        f"TIER_MODEL_NAME={shlex.quote(str(decision.get('model_name') or ''))}",
    ]
    return "\n".join(lines) + "\n"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Detect the OpenMonoAgent.ai local LLM hardware tier")
    parser.add_argument("--hardware", type=Path, help="Hardware JSON file. Default: stdin")
    parser.add_argument("--profiles", type=Path, default=DEFAULT_PROFILES)
    parser.add_argument("--shell", action="store_true")
    args = parser.parse_args(argv)
    raw = args.hardware.read_text(encoding="utf-8") if args.hardware else sys.stdin.read()
    hw = json.loads(raw or "{}")
    decision = detect(hw)
    if args.profiles.exists():
        decision = attach_profile(decision, load_profiles(args.profiles))
    if args.shell:
        sys.stdout.write(shell_assignments(decision))
    else:
        json.dump(decision, sys.stdout, indent=2)
        sys.stdout.write("\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
