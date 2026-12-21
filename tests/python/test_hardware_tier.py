#!/usr/bin/env python3
"""Unit tests for scripts/hardware_tier.py covering every routing rule."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
import hardware_tier as ht  # noqa: E402


def nvidia(name, vram_mib, cap, count=1):
    gpus = []
    for _ in range(count):
        row = {"name": name, "vram_mib": vram_mib, "vendor": "NVIDIA"}
        if cap is not None:
            row["compute_cap"] = cap
        gpus.append(row)
    return {
        "gpus": gpus,
        "ram_gib": 64,
        "system_ram_gb": 64,
    }


class HardwareTierTests(unittest.TestCase):
    def test_rule1_dual_volta(self):
        hw = nvidia("Tesla V100S", 32768, "7.0", count=2)
        d = ht.detect(hw)
        self.assertEqual(d["route"], ht.ROUTE_VOLTA)
        self.assertFalse(d["muse_inference_allowed"])
        self.assertEqual(d["profile_id"], "2x32gb")
        self.assertEqual(d["cuda_arch"], "70")

    def test_single_volta_falls_back(self):
        d = ht.detect(nvidia("Tesla V100S", 32768, "7.0"))
        self.assertEqual(d["route"], ht.ROUTE_FALLBACK)
        self.assertFalse(d["muse_inference_allowed"])
        self.assertTrue(any("Single Volta" in n for n in d["notes"]))

    def test_rule2_24gb_sm86(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 3090 Ti", 24576, "8.6"))
        self.assertEqual(d["route"], ht.ROUTE_24GB)
        self.assertEqual(d["measured"], "directly measured")
        self.assertTrue(d["muse_inference_allowed"])
        self.assertEqual(d["cuda_arch"], "86")

    def test_live_3090_ti_24564_mib(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 3090 Ti", 24564, "8.6"))
        self.assertEqual(d["route"], ht.ROUTE_24GB)
        self.assertEqual(d["profile_id"], "24gb-glimmer")
        self.assertEqual(d["max_vram_mib"], 24564)
        self.assertTrue(d["use_glimmer"])

    def test_24gb_ada_expected(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 4090", 24576, "8.9"))
        self.assertEqual(d["route"], ht.ROUTE_24GB)
        self.assertEqual(d["measured"], "expected, unverified")
        self.assertEqual(d["cuda_arch"], "89")

    def test_24gb_blackwell_arch(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 5090", 32768, "12.0"))
        self.assertEqual(d["route"], ht.ROUTE_24GB)
        self.assertEqual(d["measured"], "expected, unverified")
        self.assertEqual(d["cuda_arch"], "120")

    def test_unknown_cc_refuses_24gb_and_muse(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 3090 Ti", 24576, None))
        self.assertNotEqual(d["route"], ht.ROUTE_24GB)
        self.assertFalse(d["muse_inference_allowed"])
        self.assertFalse(d["use_glimmer"])

    def test_dual_v100s_missing_cc(self):
        d = ht.detect(nvidia("Tesla V100S", 32768, None, count=2))
        self.assertNotEqual(d["route"], ht.ROUTE_24GB)
        self.assertNotEqual(d["route"], ht.ROUTE_VOLTA)
        self.assertFalse(d["muse_inference_allowed"])
        self.assertFalse(d["use_glimmer"])

    def test_turing_16gb_note(self):
        d = ht.detect(nvidia("Tesla T4", 16384, "7.5"))
        self.assertEqual(d["route"], ht.ROUTE_QWEN4)
        self.assertTrue(any("Turing" in n for n in d["notes"]))
        self.assertFalse(any("Single Volta" in n for n in d["notes"]))
        self.assertFalse(d["muse_inference_allowed"])

    def test_rule3_7940hs_32gb(self):
        d = ht.detect({
            "gpus": [],
            "amd_igpu": True,
            "is_apu": True,
            "gfx": "gfx1103",
            "system_ram_gb": 32,
            "ram_gib": 30,
        })
        self.assertEqual(d["route"], ht.ROUTE_APU)
        self.assertEqual(d["profile_id"], "7940hs-vulkan")

    def test_rule4_8gb(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 3070", 8192, "8.6"))
        self.assertEqual(d["route"], ht.ROUTE_QWEN4)
        self.assertEqual(d["measured"], "directly measured")

    def test_12gb_inherited(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 3060", 12288, "8.6"))
        self.assertEqual(d["route"], ht.ROUTE_QWEN4)
        self.assertEqual(d["measured"], "inherited from 8 GB, unverified")

    def test_16gb_inherited(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 4080", 16384, "8.9"))
        self.assertEqual(d["route"], ht.ROUTE_QWEN4)
        self.assertEqual(d["measured"], "inherited from 8 GB, unverified")

    def test_cpu_fallback(self):
        d = ht.detect({"gpus": [], "ram_gib": 32})
        self.assertEqual(d["route"], ht.ROUTE_FALLBACK)

    def test_rule_order_volta_before_24gb(self):
        # Two 32 GB Volta cards also have max VRAM >= 24, but rule 1 wins.
        d = ht.detect(nvidia("Tesla V100S", 32768, "7.0", count=2))
        self.assertEqual(d["route"], ht.ROUTE_VOLTA)

    def test_cuda_arch_fallback_when_unknown(self):
        self.assertEqual(ht.cuda_arch_code(None), "86")
        self.assertEqual(ht.cuda_arch_code(8.6), "86")
        self.assertEqual(ht.cuda_arch_code(8.9), "89")


if __name__ == "__main__":
    unittest.main()
