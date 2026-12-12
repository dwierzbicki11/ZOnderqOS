#!/usr/bin/env python3
"""Verify the dual-architecture build helper uses the shared build queue."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
BUILD_SCRIPT = (ROOT / "verify-builds.sh").read_text(encoding="utf-8")


class BuildQueueContractTests(unittest.TestCase):
    def test_builds_use_the_shared_queue_and_preserve_intermediates(self):
        self.assertIn("zbuild", BUILD_SCRIPT)
        self.assertIn("zq build compile-arm64", BUILD_SCRIPT)
        self.assertNotIn("cosmos build", BUILD_SCRIPT)
        self.assertNotIn("rm -rf", BUILD_SCRIPT)

    def test_arm64_gate_does_not_claim_to_produce_an_iso(self):
        self.assertIn("ARM64 compile gate passed.", BUILD_SCRIPT)
        self.assertNotIn('output-arm64/ZonderqOS.iso', BUILD_SCRIPT)


if __name__ == "__main__":
    unittest.main()
