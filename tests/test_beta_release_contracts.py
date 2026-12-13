import re
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


class BetaReleaseContracts(unittest.TestCase):
    def test_criteria_tracks_pinned_stock_cosmos_version(self):
        project = (ROOT / "ZonderqOS.csproj").read_text(encoding="utf-8")
        criteria = (ROOT / "docs/BETA_RELEASE_CRITERIA.md").read_text(encoding="utf-8")
        sdk = re.search(r'<Project Sdk="Cosmos\.Sdk/([0-9.]+)"', project)
        kernel = re.search(
            r'<PackageReference Include="Cosmos\.Kernel" Version="([0-9.]+)"', project
        )
        system = re.search(
            r'<PackageReference Include="Cosmos\.Kernel\.System" Version="([0-9.]+)"',
            project,
        )
        self.assertIsNotNone(sdk)
        self.assertIsNotNone(kernel)
        self.assertIsNotNone(system)
        self.assertEqual(sdk.group(1), kernel.group(1))
        self.assertEqual(kernel.group(1), system.group(1))
        self.assertIn(f"`{sdk.group(1)}`", criteria)
        self.assertIn("stock Cosmos Kernel Gen3", criteria)

    def test_criteria_are_fail_closed_and_cover_beta_blockers(self):
        criteria = (ROOT / "docs/BETA_RELEASE_CRITERIA.md").read_text(encoding="utf-8")
        for required in (
            "Status: **BLOCKED**",
            "skipped, timed-out, or not-run check is not a pass",
            "A/B boot selection",
            "long-duration soak",
            "Physical hardware",
            "English",
            "SHA-256",
            "NO-GO",
        ):
            self.assertIn(required, criteria)

    def test_ci_contract_has_read_only_permissions_and_no_release_actions(self):
        workflow = (ROOT / ".github/workflows/beta-release-contracts.yml").read_text(
            encoding="utf-8"
        )
        self.assertRegex(workflow, r"(?m)^permissions:\n  contents: read$")
        self.assertIn("python3 -m unittest tests.test_beta_release_contracts -v", workflow)
        for forbidden in (
            "contents: write",
            "packages: write",
            "id-token: write",
            "ZONDERQ_RELEASE_PRIVATE_KEY",
            "tools/release.sh --check",
            "actions/upload-artifact",
            "git push",
        ):
            self.assertNotIn(forbidden, workflow)

    def test_release_tool_does_not_publish_automatically(self):
        release = (ROOT / "tools/release.sh").read_text(encoding="utf-8")
        self.assertIn("Nothing is pushed or published", release)
        self.assertNotRegex(release, r"(?m)^\s*git\s+push\s")


if __name__ == "__main__":
    unittest.main()
