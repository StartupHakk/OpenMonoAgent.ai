#!/usr/bin/env python3
"""Pick a Qwen4-35B-A3B profile from scripts/qwen4-profiles.json.

Hardware JSON on stdin (or --hardware). Prints the decision JSON.
Exit 2 when --override names an unknown profile.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
DEFAULT_PROFILES = ROOT / "qwen4-profiles.json"


def version_tuple(value: str) -> tuple[int, ...]:
    parts: list[int] = []
    for piece in str(value).strip().split("."):
        digits = ""
        for ch in piece:
            if ch.isdigit():
                digits += ch
            else:
                break
        parts.append(int(digits or "0"))
    return tuple(parts) or (0,)


def version_ge(have: str | None, need: str) -> bool:
    if not have:
        return False
    left = version_tuple(have)
    right = version_tuple(need)
    width = max(len(left), len(right))
    left = left + (0,) * (width - len(left))
    right = right + (0,) * (width - len(right))
    return left >= right


def load_profiles(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def flag_set(hw: dict) -> set[str]:
    return {str(f).lower() for f in hw.get("cpu_flags") or []}


def gpus(hw: dict) -> list[dict]:
    rows = []
    for index, gpu in enumerate(hw.get("gpus") or []):
        try:
            vram = int(gpu.get("vram_mib") or 0)
        except (TypeError, ValueError):
            vram = 0
        row = {
            "index": int(gpu.get("index", index)),
            "name": str(gpu.get("name") or "").strip(),
            "vram_mib": vram,
        }
        cap = gpu.get("compute_cap")
        if cap not in (None, ""):
            row["compute_cap"] = str(cap)
        rows.append(row)
    return rows


def needs_cuda12(rows: list[dict]) -> bool:
    """Volta and Turing (compute capability below 8.0), including V100 sm_70."""
    for gpu in rows:
        cap = gpu.get("compute_cap")
        if not cap:
            continue
        if version_tuple(str(cap)) < (8,):
            return True
    return False


def disk_is_slow(hw: dict, table: dict) -> bool:
    policy = table.get("disk") or {}
    if policy.get("slow_if_rotational") and hw.get("disk_rotational") is True:
        return True
    mbps = hw.get("disk_mbps")
    limit = policy.get("slow_mbps_below")
    if mbps is None or limit is None:
        return False
    try:
        return float(mbps) < float(limit)
    except (TypeError, ValueError):
        return False


def _in_range(value: int, low, high) -> bool:
    if low is not None and value < int(low):
        return False
    if high is not None and value > int(high):
        return False
    return True


def is_rtx3060_12gb(gpu: dict) -> bool:
    """The RTX 3060 12 GB rule from scripts/rtx3060-12gb.sh cmd_detect. Keep the two in sync:
    the name matches "rtx 3060" (case-insensitive), is not a 3060 Ti or a Super, and the card
    reports 11000-14000 MiB."""
    name = str(gpu.get("name") or "").lower()
    if re.search(r"3060\s*ti", name) or "super" in name:
        return False
    if not re.search(r"rtx\s*3060", name):
        return False
    return 11000 <= int(gpu.get("vram_mib") or 0) <= 14000


#: Names accepted by a row's match.exclude_gpu.
GPU_EXCLUSIONS = {"rtx3060-12gb": is_rtx3060_12gb}


def resident_budget_from_ram(rule: dict, ram_gib: int) -> int:
    """min(max_gib, max(min_gib, ram_gib - headroom_gib)): a resident budget that cannot
    over-commit a low-RAM box."""
    top = int(rule.get("max_gib", 16))
    headroom = int(rule.get("headroom_gib", 9))
    floor = int(rule.get("min_gib", 2))
    return min(top, max(floor, int(ram_gib) - headroom))


def profile_matches(profile: dict, hw: dict, rows: list[dict]) -> bool:
    match = profile.get("match") or {}
    count = len(rows)
    if "gpu_count" in match and count != int(match["gpu_count"]):
        return False
    if "gpu_count_min" in match and count < int(match["gpu_count_min"]):
        return False
    total = sum(g["vram_mib"] for g in rows)
    primary = rows[0]["vram_mib"] if rows else 0
    if "vram_total_mib_min" in match or "vram_total_mib_max" in match:
        if not _in_range(total, match.get("vram_total_mib_min"), match.get("vram_total_mib_max")):
            return False
    if "vram_mib_min" in match or "vram_mib_max" in match:
        if count != 1:
            return False
        if not _in_range(primary, match.get("vram_mib_min"), match.get("vram_mib_max")):
            return False
    if "vram_each_mib_min" in match or "vram_each_mib_max" in match:
        if not rows:
            return False
        for gpu in rows:
            if not _in_range(gpu["vram_mib"], match.get("vram_each_mib_min"), match.get("vram_each_mib_max")):
                return False
    if "amd_igpu" in match and bool(hw.get("amd_igpu")) != bool(match["amd_igpu"]):
        return False
    if "amd_igpu_mode" in match and bool(hw.get("amd_igpu_mode")) != bool(match["amd_igpu_mode"]):
        return False
    ram = int(hw.get("ram_gib") or 0)
    if "ram_gib_min" in match or "ram_gib_max" in match:
        if not _in_range(ram, match.get("ram_gib_min"), match.get("ram_gib_max")):
            return False
    for key in match.get("exclude_gpu") or []:
        rule = GPU_EXCLUSIONS.get(str(key))
        if rule is None:
            raise SystemExit(f"Unknown exclude_gpu rule '{key}' in profile {profile.get('id')}")
        if any(rule(gpu) for gpu in rows):
            return False
    missing = [str(f).lower() for f in match.get("require_missing_flags") or []]
    have = flag_set(hw)
    if any(flag in have for flag in missing):
        return False
    return True


def toolkit_major(hw: dict, rows: list[dict], package: str) -> str:
    """CUDA toolkit major a source build must compile with. Empty if the driver is too old."""
    cuda = str(hw.get("cuda") or "")
    if package == "cuda12":
        return "12"
    if package == "cuda13":
        return "13"
    if package != "source":
        return ""
    if needs_cuda12(rows):
        return "12" if version_ge(cuda, "12.0") else ""
    if version_ge(cuda, "13.0"):
        return "13"
    if version_ge(cuda, "12.0"):
        return "12"
    return ""


def choose_cuda(hw: dict, table: dict, rows: list[dict] | None = None) -> tuple[str | None, str]:
    packages = table.get("cuda_packages") or {}
    cuda = hw.get("cuda") or ""
    # Higher major first so 13 wins over 12 when both minima match.
    ordered = sorted(
        packages.items(),
        key=lambda item: version_tuple(str((item[1] or {}).get("min_version") or "0")),
        reverse=True,
    )
    picked: tuple[str | None, str] = (None, "")
    for name, spec in ordered:
        if version_ge(str(cuda) if cuda else None, str(spec.get("min_version") or "0")):
            picked = (name, str(spec.get("file") or ""))
            break
    # V100 (sm_70) and other pre-Ampere cards were tested on the cuda12 build.
    if picked[0] == "cuda13" and needs_cuda12(rows or []):
        spec12 = packages.get("cuda12") or {}
        if version_ge(str(cuda) if cuda else None, str(spec12.get("min_version") or "12.0")):
            return "cuda12", str(spec12.get("file") or "")
    return picked


def quant_files(table: dict, quant: str) -> list[dict]:
    spec = (table.get("quants") or {}).get(quant) or {}
    folder = spec.get("folder") or quant
    base = str(table.get("weights_base") or "").rstrip("/")
    files = []
    for item in spec.get("files") or []:
        name = item["name"]
        files.append({
            "name": name,
            "bytes": int(item.get("bytes") or 0),
            "sha256": str(item.get("sha256") or ""),
            "url": f"{base}/{folder}/{name}",
        })
    return files


def tensor_split(rows: list[dict]) -> str:
    return ",".join(str(g["vram_mib"]) for g in rows)


def cpu_note(hw: dict) -> str:
    have = flag_set(hw)
    parts = []
    for flag in ("avx2", "fma", "f16c"):
        parts.append(f"{flag.upper()} {'yes' if flag in have else 'no'}")
    return "CPU flags: " + ", ".join(parts)


def gpu_note(rows: list[dict]) -> str:
    if not rows:
        return "no NVIDIA GPU"
    bits = [f"{g['name'] or 'GPU'} {g['vram_mib']} MiB" for g in rows]
    total = sum(g["vram_mib"] for g in rows)
    return f"{len(rows)} GPU(s), {total} MiB total ({'; '.join(bits)})"


def fallback_decision(table: dict, hw: dict, reason: str, *, slow: bool) -> dict:
    fb = table.get("fallback") or {}
    return {
        "profile_id": fb.get("id") or "llama",
        "status": fb.get("status") or "fallback",
        "backend": "llama",
        "use_qwen4": False,
        "package": None,
        "package_file": None,
        "quant": None,
        "quant_label": None,
        "server": None,
        "client": table.get("client"),
        "cmake_flags": [],
        "tensor_split": "",
        "llama_args": [],
        "parallel_slots": 1,
        "omit_reasoning_effort": True,
        "model_name": table.get("model_name"),
        "model_file": None,
        "model_shards": [],
        "slow_disk": slow,
        "override": False,
        "reason": reason,
        "hardware": hw,
        "argv": [],
    }


#: Values the v0.2.26 engine accepts for --mtp-q4. Older profile rows wrote the
#: drafter runtime format ("q4_0"); that runtime is the fully quantized one, "all".
MTP_Q4_VALUES = ("all", "proj", "head")
MTP_Q4_LEGACY = {"q4_0": "all", "q4": "all"}

#: Engine flags a profile may set on top of the config Strata's setup writes.
#: The model file flags (--pack, --native, --ple-gguf, --expert-profile, --mtp)
#: always come from Strata's setup, never from the profile.
#: --vram-reserve-mib and --spec are left to Strata's setup, which measures the
#: box; the engine has no --lock-expert-arena flag, so it is never passed.
OVERLAY_VALUE_FLAGS = (
    "--kv", "--max-context", "--prefill", "--spec-min-p", "--expert-cache",
    "--ple-io", "--resident-budget-gib",
    "--layer-split", "--gpus", "--batch", "--reasoning-budget-tokens",
)
#: Config key of the drafter depth K. Strata 0.2.29 turns it into --spec K at the
#: start (with --mtp <qwen4_mtp>), so the profile sets the key, not --spec.
MTP_SPEC_KEY = "qwen4_mtp_spec"
OVERLAY_BOOL_FLAGS: tuple[str, ...] = ("--mmap-experts",)


def mtp_q4_value(value) -> str:
    """A valid --mtp-q4 value, or "" when the profile does not ask for one."""
    if value is None or value is False:
        return ""
    text = str(value).strip().lower()
    text = MTP_Q4_LEGACY.get(text, text)
    return text if text in MTP_Q4_VALUES else ""


def cuda_arch(rows: list[dict]) -> str:
    """CMAKE_CUDA_ARCHITECTURES for the detected GPUs, e.g. "86-real" for an RTX 3060 (8.6)."""
    archs = []
    for gpu in rows:
        cap = str(gpu.get("compute_cap") or "").strip()
        if not cap:
            continue
        digits = cap.replace(".", "")
        if digits.isdigit():
            arch = f"{digits}-real"
            if arch not in archs:
                archs.append(arch)
    return ";".join(archs)


def strata_setup_args(table: dict, server: dict, package, toolkit: str, rows: list[dict]) -> list[str]:
    """Arguments for Strata's own ./setup.sh (it downloads nothing we already have,
    prepares the trunk view, the pack, the expert profile and the MTP runtime, and
    writes the server config that serve/server.py runs)."""
    setup = table.get("strata_setup") or {}
    args = [
        "--family", str(setup.get("family") or "qwen4-35b-a3b"),
        "--model", str(server.get("quant") or ""),
        "--context", str(server.get("context")),
        "--kv", str(server.get("kv") or "int8"),
        "--vision", "no",
        "--parallel", "1",
    ]
    # Strata 0.2.28+ skips the draft layer when the main files are already on disk and
    # MTP is left on auto (our --gguf-dir case), so the row's spec would never run.
    # Ask for it by name; a row that was measured without it says mtp_mode "off".
    mtp_mode = str(server.get("mtp_mode") or "").strip().lower()
    spec = server.get("spec")
    if mtp_mode == "off":
        args += ["--mtp", "off"]
    elif isinstance(spec, int) and not isinstance(spec, bool) and spec > 0:
        args += ["--mtp", "on"]
    major = {"cuda12": "12", "cuda13": "13"}.get(str(package or ""), toolkit or "")
    if major in ("12", "13"):
        args += ["--cuda", major]
    if server.get("resident_budget_gib") is not None:
        args += ["--resident-budget-gib", str(server["resident_budget_gib"])]
    if server.get("gpus") and len(server["gpus"]) > 1:
        args += ["--gpus", ",".join(str(i) for i in server["gpus"])]
        if server.get("layer_split"):
            args += ["--layer-split", str(server["layer_split"])]
    return args


def apply_strata_config(cfg: dict, decision: dict, exe: str = "", host: str = "", key: str = "") -> list[str]:
    """Put the profile's engine settings, the locally built engine (source rows),
    the bind address and the shared key into the config Strata's setup wrote.
    Returns what changed (the key is never named by value)."""
    changed: list[str] = []
    args = list(cfg.get("args") or [])
    overlay = list(decision.get("argv") or [])

    def set_value(flag: str, value: str) -> None:
        if flag in args:
            i = args.index(flag)
            if i + 1 < len(args) and not str(args[i + 1]).startswith("--"):
                if str(args[i + 1]) != value:
                    args[i + 1] = value
                    changed.append(f"{flag} {value}")
                return
            args.insert(i + 1, value)
        else:
            args.extend([flag, value])
        changed.append(f"{flag} {value}")

    i = 0
    while i < len(overlay):
        flag = str(overlay[i])
        nxt = str(overlay[i + 1]) if i + 1 < len(overlay) else ""
        if flag in OVERLAY_VALUE_FLAGS and nxt and not nxt.startswith("--"):
            # "auto" keeps whatever Strata's setup chose for this box.
            if nxt != "auto":
                set_value(flag, nxt)
            i += 2
            continue
        if flag in OVERLAY_BOOL_FLAGS:
            if flag not in args:
                args.append(flag)
                changed.append(flag)
            i += 1
            continue
        i += 2 if nxt and not nxt.startswith("--") else 1
    if "--parallel" in args:
        j = args.index("--parallel")
        del args[j:j + 2]
        changed.append("dropped --parallel (one slot)")
    cfg["args"] = args
    spec = (decision.get("server") or {}).get("spec")
    if isinstance(spec, int) and spec > 0 and cfg.get(MTP_SPEC_KEY) != spec:
        cfg[MTP_SPEC_KEY] = spec
        changed.append(f"{MTP_SPEC_KEY} {spec}")
    if exe and cfg.get("exe") != exe:
        cfg["exe"] = exe
        changed.append("exe " + exe)
    if host and cfg.get("host") != host:
        cfg["host"] = host
        changed.append("host " + host)
    if key and cfg.get("api_key") != key:
        cfg["api_key"] = key
        changed.append("shared api key")
    if cfg.get("parallel") not in (None, 1):
        cfg["parallel"] = 1
        changed.append("parallel 1")
    return changed


def server_argv(server: dict | None) -> list[str]:
    """Engine flags for one slot. Never emits --parallel (v0.2.26 rejects it with --batch)."""
    if not server:
        return []
    argv = [
        "--kv", str(server.get("kv") or "int8"),
        "--max-context", str(server.get("context")),
        "--prefill", str(server.get("prefill")),
        "--spec", str(server.get("spec")),
    ]
    # A row with the draft layer on may leave spec_min_p out: Strata forces 0.5 then.
    if server.get("spec_min_p") is not None:
        argv += ["--spec-min-p", str(server["spec_min_p"])]
    if server.get("expert_cache") is not None:
        argv += ["--expert-cache", str(server["expert_cache"])]
    if server.get("vram_reserve_mib") is not None:
        argv += ["--vram-reserve-mib", str(server["vram_reserve_mib"])]
    elif server.get("vram_reserve") is not None:
        argv += ["--vram-reserve", str(server["vram_reserve"])]
    if server.get("ple_io"):
        argv += ["--ple-io", str(server["ple_io"])]
    mtp_q4 = mtp_q4_value(server.get("mtp"))
    if mtp_q4:
        argv += ["--mtp-q4", mtp_q4]
    if server.get("resident_budget_gib") is not None:
        argv += ["--resident-budget-gib", str(server["resident_budget_gib"])]
    if server.get("mmap_experts") is True:
        argv += ["--mmap-experts"]
    if server.get("lock_expert_arena") is True:
        argv += ["--lock-expert-arena"]
    if server.get("stream_experts") is False:
        argv += ["--no-stream-experts"]
    if server.get("layer_split"):
        argv += ["--layer-split", str(server["layer_split"])]
    if server.get("gpus"):
        argv += ["--gpus", ",".join(str(i) for i in server["gpus"])]
    if server.get("batch") is not None:
        # One slot is --batch N. v0.2.26 rejects --parallel together with --batch.
        argv += ["--batch", str(server["batch"])]
    if server.get("reasoning_budget_tokens") is not None:
        argv += ["--reasoning-budget-tokens", str(server["reasoning_budget_tokens"])]
    return argv


def mtp_drafter(table: dict, server: dict) -> dict | None:
    """The drafter qwen4.sh mtp-drafter builds after Strata's setup: Qwen repo, revision, experts format."""
    spec = table.get("mtp_drafter") or {}
    if not spec.get("revision"):
        return None
    return {
        "repo": spec.get("repo") or "Qwen/Qwen4-35B-A3B",
        "revision": spec["revision"],
        "experts": str(server.get("mtp_experts") or spec.get("experts") or "q8_0"),
    }


def glimmer_owns_box(hw: dict) -> bool:
    """December 2026 routing: Glimmer takes 24 GB+ NVIDIA, dual Volta, and the 7940HS brick."""
    try:
        import hardware_tier
    except ImportError:
        sys.path.insert(0, str(ROOT))
        import hardware_tier
    return bool(hardware_tier.detect(hw).get("use_glimmer"))


def decide(hw: dict, table: dict, override: str | None = None) -> dict:
    rows = gpus(hw)
    slow = disk_is_slow(hw, table)
    ram = int(hw.get("ram_gib") or 0)
    cuda = hw.get("cuda") or ""
    base_reason_bits = [
        gpu_note(rows),
        f"{ram} GiB RAM",
        f"CUDA {cuda or 'unknown'}",
        cpu_note(hw),
    ]
    if hw.get("disk_rotational") is True:
        base_reason_bits.append("rotational disk")
    elif hw.get("disk_mbps") is not None:
        base_reason_bits.append(f"disk {hw.get('disk_mbps')} MB/s")
    else:
        base_reason_bits.append("disk speed not measured")
    detected = "; ".join(base_reason_bits)

    chosen = None
    overridden = False
    if override:
        key = override.strip()
        if key in ("", "auto"):
            key = ""
        if key:
            overridden = True
            if key in ("llama", "llama.cpp", "qwen"):
                reason = f"Override --qwen4-profile={key}. {detected}. Using llama.cpp."
                decision = fallback_decision(table, hw, reason, slow=slow)
                decision["override"] = True
                decision["slow_disk"] = False
                return decision
            for profile in table.get("profiles") or []:
                if profile.get("id") == key:
                    chosen = profile
                    break
            if chosen is None:
                known = ", ".join(p.get("id", "") for p in table.get("profiles") or [])
                raise SystemExit(f"Unknown Qwen4 profile '{key}'. Known profiles: {known}, llama")

    if chosen is None and slow:
        reason = (
            f"Slow disk. {detected}. Strata streams experts from disk, so "
            "OpenMonoAgent.ai keeps llama.cpp."
        )
        return fallback_decision(table, hw, reason, slow=True)

    if chosen is None and glimmer_owns_box(hw):
        reason = (
            f"Hardware tier routes this machine to Muse Glimmer 1.5 30B. {detected}. "
            "Qwen4 is the default only on 8 to 16 GB NVIDIA cards."
        )
        return fallback_decision(table, hw, reason, slow=False)

    if chosen is None:
        for profile in table.get("profiles") or []:
            if profile.get("auto") is False:
                continue  # opt-in rows are only reached through --qwen4-profile=<id>
            if profile_matches(profile, hw, rows):
                chosen = profile
                break

    if chosen is None:
        if len(rows) >= 2:
            why = (
                f"No Qwen4 tier for {len(rows)} GPUs with this VRAM/RAM combination "
                f"(the rows in scripts/qwen4-profiles.json cover specific tiers). "
                f"{detected}. Leaving the existing llama.cpp pick in place."
            )
        elif len(rows) == 1:
            why = (
                f"No Qwen4 tier for this GPU and RAM. {detected}. "
                "Leaving the existing llama.cpp pick in place."
            )
        else:
            why = (
                f"No Qwen4 tier for this CPU. {detected}. "
                "Leaving the existing llama.cpp pick in place."
            )
        return fallback_decision(table, hw, why, slow=False)

    server = dict(chosen.get("server") or {})
    budget_rule = server.pop("resident_budget_from_ram", None)
    if budget_rule:
        # Resolved here so the engine argv and Strata's setup get the same number.
        server["resident_budget_gib"] = resident_budget_from_ram(budget_rule, ram)
    quant = str(server.get("quant") or "")
    quant_spec = (table.get("quants") or {}).get(quant) or {}
    shards = quant_files(table, quant) if quant else []
    flags = flag_set(hw)
    source = table.get("source_build") or {}
    missing = [f for f in source.get("when_missing_flags") or [] if f.lower() not in flags]
    force_source = server.get("package") == "source" or bool(missing)
    cmake = list(source.get("cmake_flags") or []) if force_source else []
    if force_source:
        cmake += list(chosen.get("cmake_flags_extra") or [])
        cmake += list(source.get("cmake_flags_common") or [])
        arch = cuda_arch(rows)
        if arch:
            cmake.append(f"-DCMAKE_CUDA_ARCHITECTURES={arch}")

    package = None
    package_file = None
    package_note = ""
    strata_unusable = ""
    # A Docker llama.cpp row (the iGPU Vulkan image): no Strata package, no CUDA.
    docker_llama = str(chosen.get("backend") or "") == "llama" and bool(chosen.get("docker"))
    if docker_llama:
        force_source = False
        cmake = []
        package_note = "llama.cpp Docker image"
    elif force_source:
        package = "source"
        package_note = str(source.get("note") or "source build")
    else:
        package, package_file = choose_cuda(hw, table, rows)
        if package is None:
            strata_unusable = (
                f"the driver reports CUDA {cuda or 'unknown'}, older than the cuda12 package"
            )
            if len(rows) <= 1:
                reason = (
                    f"Profile {chosen.get('id')} needs a Strata CUDA package, but {strata_unusable}. "
                    f"{detected}. OpenMonoAgent.ai keeps llama.cpp."
                )
                return fallback_decision(table, hw, reason, slow=False)

    backend = str(chosen.get("backend") or "strata")
    llama_args: list[str] = []
    split = ""
    multi = table.get("strata_multigpu") or {}
    max_gpus = int(multi.get("max_gpus") or 2)
    strata_split = (
        len(rows) > 1
        and bool(multi.get("supported"))
        and len(rows) <= max_gpus
        and not strata_unusable
        and backend == "strata"
    )
    multi_note = ""
    if strata_split:
        server["layer_split"] = server.get("layer_split") or multi.get("split_value") or "auto"
        server["gpus"] = server.get("gpus") or [gpu["index"] for gpu in rows]
        flag = str(multi.get("split_flag") or "--layer-split")
        multi_note = (
            f"Strata layer split {server['layer_split']} across {len(rows)} GPUs "
            f"({flag} {server['layer_split']})."
        )
    elif len(rows) > 1 and backend == "strata":
        backend = "llama"
        split = tensor_split(rows)
        llama_args = ["--split-mode", "layer", "--tensor-split", split]
        why = strata_unusable or (
            f"Strata layer split is verified for up to {max_gpus} GPUs, and this box has {len(rows)}"
        )
        multi_note = (
            f"Strata is not usable ({why}). "
            f"OpenMonoAgent.ai is using llama.cpp with tensor split across {len(rows)} GPUs ({split})."
        )

    status = str(chosen.get("status") or "")
    bits = [f"Profile {chosen.get('id')} ({status}).", detected]
    if overridden:
        bits.insert(0, f"Override --qwen4-profile={override}.")
    if slow and overridden:
        bits.append("Warning: the disk looks slow for Strata expert streaming.")
    bits.append(str(chosen.get("summary") or ""))
    if package == "source":
        bits.append("Package: source build. Flags: " + " ".join(cmake))
    elif package:
        bits.append(f"Package: {package} ({package_file}).")
    if multi_note:
        bits.append(multi_note)
    if missing and chosen.get("id") != "cpu-no-avx2" and not docker_llama:
        bits.append(
            "AVX2 is missing, so the shipped binary is not used. "
            + str(source.get("note") or "")
        )

    client = dict(table.get("client") or {})
    client.update(chosen.get("client") or {})
    toolkit = toolkit_major(hw, rows, package if package in ("cuda12", "cuda13", "source") else "")
    return {
        "profile_id": chosen.get("id"),
        "status": status,
        "backend": backend,
        "use_qwen4": True,
        "package": package,
        "package_file": package_file,
        "cuda_toolkit": toolkit,
        "package_note": package_note,
        "quant": quant,
        "quant_label": quant_spec.get("label") or quant,
        "server": server,
        "client": client,
        "cmake_flags": cmake,
        "tensor_split": split,
        "llama_args": llama_args,
        "parallel_slots": int(client.get("parallel_slots") or 1),
        "omit_reasoning_effort": bool(client.get("omit_reasoning_effort", False)),
        "model_name": table.get("model_name"),
        "model_file": shards[0]["name"] if shards else None,
        "model_url": shards[0]["url"] if shards else None,
        "model_shards": shards,
        "slow_disk": False if overridden else slow,
        "override": overridden,
        "gpu_count": len(rows),
        "reason": " ".join(bit for bit in bits if bit),
        "hardware": hw,
        "argv": server_argv(server) if backend == "strata" else [],
        "strata_setup_args": strata_setup_args(table, server, package, toolkit, rows) if backend == "strata" else [],
        "cuda_arch": cuda_arch(rows),
        "docker": chosen.get("docker") if backend == "llama" else None,
        "mtp_drafter": mtp_drafter(table, server) if backend == "strata" else None,
        "strata_version": table.get("strata_version"),
        "engine": table.get("engine"),
        "engine_version": table.get("engine_version"),
    }


def shell_assignments(decision: dict) -> str:
    import shlex

    use = "1" if decision.get("use_qwen4") else "0"
    slow = "1" if decision.get("slow_disk") else "0"
    # Slow disk skips Flash-Next as well. A normal "no Qwen4 tier" result does not.
    force_llama = "1" if decision.get("slow_disk") else "0"
    server = decision.get("server") or {}
    docker = decision.get("docker") or {}
    lines = [
        f"QWEN4_PROFILE={shlex.quote(str(decision.get('profile_id') or ''))}",
        f"QWEN4_STATUS={shlex.quote(str(decision.get('status') or ''))}",
        f"QWEN4_BACKEND={shlex.quote(str(decision.get('backend') or 'llama'))}",
        f"QWEN4_USE={use}",
        f"QWEN4_PACKAGE={shlex.quote(str(decision.get('package') or ''))}",
        f"QWEN4_PACKAGE_FILE={shlex.quote(str(decision.get('package_file') or ''))}",
        f"QWEN4_QUANT={shlex.quote(str(decision.get('quant') or ''))}",
        f"QWEN4_QUANT_LABEL={shlex.quote(str(decision.get('quant_label') or ''))}",
        f"QWEN4_CONTEXT={int(server.get('context') or 0)}",
        f"QWEN4_EXPERT_CACHE={shlex.quote('' if server.get('expert_cache') is None else str(server.get('expert_cache')))}",
        f"QWEN4_MODEL_FILE={shlex.quote(str(decision.get('model_file') or ''))}",
        f"QWEN4_MODEL_URL={shlex.quote(str(decision.get('model_url') or ''))}",
        f"QWEN4_MODEL_NAME={shlex.quote(str(decision.get('model_name') or ''))}",
        f"QWEN4_TENSOR_SPLIT={shlex.quote(str(decision.get('tensor_split') or ''))}",
        f"QWEN4_GPU_COUNT={int(decision.get('gpu_count') or 0)}",
        f"QWEN4_REASON={shlex.quote(str(decision.get('reason') or ''))}",
        f"QWEN4_CMAKE_FLAGS={shlex.quote(' '.join(decision.get('cmake_flags') or []))}",
        f"QWEN4_KV={shlex.quote(str(server.get('kv') or ''))}",
        f"QWEN4_PARALLEL_SLOTS={int(decision.get('parallel_slots') or 1)}",
        f"QWEN4_DOCKER_ARGS={shlex.quote(' '.join(docker.get('args') or []))}",
        f"QWEN4_DOCKER_ENV={shlex.quote(' '.join(f'{k}={v}' for k, v in (docker.get('env') or {}).items()))}",
        f"QWEN4_DOCKER_MIN_BUILD={int(docker.get('min_build') or 0)}",
        f"QWEN4_DOCKER_LOAD_MODE={shlex.quote(str(docker.get('load_mode') or ''))}",
        f"SLOW_DISK={slow}",
        f"QWEN4_FORCE_LLAMA={force_llama}",
        f"CAN_QWEN4={use}",
    ]
    if decision.get("backend") == "strata" and decision.get("use_qwen4"):
        lines.append("STRATA_FLAVOR=qwen4-0.2.26")
    else:
        lines.append("STRATA_FLAVOR=")
    return "\n".join(lines) + "\n"


def main_apply_config(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="Apply a Qwen4 decision to a Strata server config")
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--decision", type=Path, required=True)
    parser.add_argument("--exe", default="")
    parser.add_argument("--host", default="")
    parser.add_argument("--key-env", default="", help="Name of an env var holding the shared key")
    args = parser.parse_args(argv)
    import os
    cfg = json.loads(args.config.read_text(encoding="utf-8"))
    decision = json.loads(args.decision.read_text(encoding="utf-8"))
    key = os.environ.get(args.key_env, "") if args.key_env else ""
    changed = apply_strata_config(cfg, decision, exe=args.exe, host=args.host, key=key)
    if changed:
        tmp = args.config.with_name(args.config.name + ".tmp")
        tmp.write_text(json.dumps(cfg, indent=1) + "\n", encoding="utf-8")
        os.chmod(tmp, 0o600)
        tmp.replace(args.config)
    print("Strata config: " + (", ".join(changed) if changed else "already matches the profile"))
    return 0


def main(argv: list[str] | None = None) -> int:
    argv = list(sys.argv[1:] if argv is None else argv)
    if argv and argv[0] == "apply-config":
        return main_apply_config(argv[1:])
    parser = argparse.ArgumentParser(description="Select a Qwen4 hardware profile")
    parser.add_argument("--profiles", type=Path, default=DEFAULT_PROFILES)
    parser.add_argument("--hardware", type=Path, help="Hardware JSON file. Default: stdin")
    parser.add_argument("--override", default="", help="Profile id to force")
    parser.add_argument("--shell", action="store_true", help="Print shell assignments")
    args = parser.parse_args(argv)

    raw = args.hardware.read_text(encoding="utf-8") if args.hardware else sys.stdin.read()
    hw = json.loads(raw or "{}")
    table = load_profiles(args.profiles)
    try:
        decision = decide(hw, table, args.override or None)
    except SystemExit as exc:
        print(str(exc), file=sys.stderr)
        return 2
    if args.shell:
        sys.stdout.write(shell_assignments(decision))
    else:
        json.dump(decision, sys.stdout, indent=2)
        sys.stdout.write("\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
