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
    return {
        "gpus": [
            {"name": name, "vram_mib": vram_mib, "compute_cap": cap, "vendor": "NVIDIA"}
            for _ in range(count)
        ],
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

    def test_single_volta_falls_back(self):
        d = ht.detect(nvidia("Tesla V100S", 32768, "7.0"))
        self.assertEqual(d["route"], ht.ROUTE_FALLBACK)
        self.assertFalse(d["muse_inference_allowed"])

    def test_rule2_24gb_sm86(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 3090 Ti", 24576, "8.6"))
        self.assertEqual(d["route"], ht.ROUTE_24GB)
        self.assertEqual(d["measured"], "directly measured")
        self.assertTrue(d["muse_inference_allowed"])

    def test_24gb_ada_expected(self):
        d = ht.detect(nvidia("NVIDIA GeForce RTX 4090", 24576, "8.9"))
        self.assertEqual(d["route"], ht.ROUTE_24GB)
        self.assertEqual(d["measured"], "expected, unverified")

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


if __name__ == "__main__":
    unittest.main()
