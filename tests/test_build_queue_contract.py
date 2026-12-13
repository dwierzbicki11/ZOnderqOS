#!/usr/bin/env python3
"""Verify the dual-architecture build helper uses the shared build queue."""
from pathlib import Path
import subprocess
import unittest

ROOT = Path(__file__).resolve().parents[1]
BUILD_SCRIPT = (ROOT / "verify-builds.sh").read_text(encoding="utf-8")
ZQ_TOOL = ROOT / "tools/zq"
SOAK_SCRIPT = (ROOT / "tools/qemu-ram-soak-60min.sh").read_text(encoding="utf-8")
USB_SCRIPT = (ROOT / "tools/prepare-zonderq-usb.sh").read_text(encoding="utf-8")


class BuildQueueContractTests(unittest.TestCase):
    def test_builds_use_the_shared_queue_and_preserve_intermediates(self):
        self.assertIn('"$ROOT_DIR/tools/zq" build x64', BUILD_SCRIPT)
        self.assertIn('"$ROOT_DIR/tools/zq" build compile-arm64', BUILD_SCRIPT)
        self.assertNotIn("cosmos build", BUILD_SCRIPT)
        self.assertNotIn("rm -rf", BUILD_SCRIPT)

    def test_arm64_gate_does_not_claim_to_produce_an_iso(self):
        self.assertIn("ARM64 compile gate passed.", BUILD_SCRIPT)
        self.assertNotIn('output-arm64/ZonderqOS.iso', BUILD_SCRIPT)

    def test_queue_tool_resolves_the_current_checkout_x64_build_script(self):
        result = subprocess.run([str(ZQ_TOOL), "list"], cwd=ROOT, check=True,
                                capture_output=True, text=True)
        self.assertRegex(result.stdout, r"(?m)^\s*x64\s+tools/build-cosmos-3099-x64\.sh$")

    def test_ram_soak_uses_queued_build_and_qemu_with_english_messages(self):
        self.assertIn('"$ROOT_DIR/tools/zq" build x64', SOAK_SCRIPT)
        self.assertIn('"$ROOT_DIR/tools/zq" qemu python3 -u', SOAK_SCRIPT)
        self.assertNotIn("cosmos build", SOAK_SCRIPT)
        self.assertNotIn("Brak", SOAK_SCRIPT)
        self.assertNotIn("WERDYKT", SOAK_SCRIPT)

    def test_usb_preservation_notice_is_english(self):
        self.assertIn("Formatting skipped; existing user data will be preserved.", USB_SCRIPT)
        self.assertNotIn("pominiete", USB_SCRIPT)


if __name__ == "__main__":
    unittest.main()
