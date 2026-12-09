#!/usr/bin/env python3
"""Behavioural tests for the release trust-root tooling.

tools/release-keygen.sh and the preflight of tools/release.sh are executed for
real against temporary directories / a throwaway git repository. The full
build path of release.sh is exercised by a real release, not here.
"""
import re
from pathlib import Path
import os
import shutil
import stat
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
KEYGEN = ROOT / "tools/release-keygen.sh"
RELEASE = ROOT / "tools/release.sh"
CSPROJ = (ROOT / "ZonderqOS.csproj").read_text(encoding="utf-8")


def sh(cmd, cwd=None, env=None):
    full_env = dict(os.environ)
    full_env.update(env or {})
    return subprocess.run(cmd, cwd=cwd, env=full_env, capture_output=True, text=True)


class ReleaseKeygenTests(unittest.TestCase):
    def test_generates_private_600_and_public_and_refuses_overwrite(self):
        with tempfile.TemporaryDirectory() as d:
            key_dir = Path(d) / "private"
            pub = Path(d) / "pub" / "release.pub"
            env = {"ZONDERQ_RELEASE_KEY_DIR": str(key_dir), "ZONDERQ_RELEASE_PUBLIC_KEY_OUT": str(pub)}
            first = sh([str(KEYGEN)], env=env)
            self.assertEqual(first.returncode, 0, first.stderr)
            private = key_dir / "zonderq-release-ed25519.private.pem"
            self.assertEqual(stat.S_IMODE(private.stat().st_mode), 0o600)
            self.assertIn("PRIVATE KEY", private.read_text())
            self.assertIn("BEGIN PUBLIC KEY", pub.read_text())
            self.assertNotIn("PRIVATE", pub.read_text())
            self.assertIn("ed25519:", first.stdout)
            again = sh([str(KEYGEN)], env=env)
            self.assertNotEqual(again.returncode, 0)
            self.assertIn("refusing to overwrite", again.stderr)

    def test_refuses_private_key_inside_repository(self):
        with tempfile.TemporaryDirectory() as d:
            env = {"ZONDERQ_RELEASE_KEY_DIR": str(ROOT / "keys" / "nope"),
                   "ZONDERQ_RELEASE_PUBLIC_KEY_OUT": str(Path(d) / "release.pub")}
            result = sh([str(KEYGEN)], env=env)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("outside the repository", result.stderr)
            self.assertFalse((ROOT / "keys" / "nope").exists())


class ReleasePreflightTests(unittest.TestCase):
    """Run `release.sh --check` inside a throwaway git repository."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        base = Path(self.tmp.name)
        self.repo = base / "repo"
        (self.repo / "tools").mkdir(parents=True)
        (self.repo / "source/Core").mkdir(parents=True)
        (self.repo / "keys").mkdir()
        shutil.copy(RELEASE, self.repo / "tools/release.sh")
        shutil.copy(ROOT / "source/Core/KernelBuildInfo.cs", self.repo / "source/Core/KernelBuildInfo.cs")
        self.private = base / "release.pem"
        subprocess.run(["openssl", "genpkey", "-algorithm", "ED25519", "-out", str(self.private)],
                       check=True, capture_output=True)
        os.chmod(self.private, 0o600)
        subprocess.run(["openssl", "pkey", "-in", str(self.private), "-pubout",
                        "-out", str(self.repo / "keys/zonderq-release-ed25519.pub")],
                       check=True, capture_output=True)
        for cmd in (["git", "init", "-q"], ["git", "add", "-A"],
                    ["git", "-c", "user.name=t", "-c", "user.email=t@example.invalid",
                     "commit", "-q", "-m", "init"]):
            subprocess.run(cmd, cwd=self.repo, check=True, capture_output=True)
        self.env = {"ZONDERQ_RELEASE_PRIVATE_KEY": str(self.private)}

    def tearDown(self):
        self.tmp.cleanup()

    def check(self):
        return sh([str(self.repo / "tools/release.sh"), "--check"], cwd=self.repo, env=self.env)

    def test_clean_tree_with_matching_key_passes(self):
        result = self.check()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Preflight: PASS", result.stdout)

    def test_dirty_tree_is_refused(self):
        info = self.repo / "source/Core/KernelBuildInfo.cs"
        info.write_text(info.read_text() + "\n// local edit\n")
        result = self.check()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("uncommitted changes", result.stderr)

    def test_untracked_build_input_is_refused(self):
        (self.repo / "source/Extra.cs").write_text("class Extra {}\n")
        result = self.check()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Untracked files", result.stderr)

    def test_mismatched_private_key_is_refused(self):
        other = Path(self.tmp.name) / "other.pem"
        subprocess.run(["openssl", "genpkey", "-algorithm", "ED25519", "-out", str(other)],
                       check=True, capture_output=True)
        os.chmod(other, 0o600)
        self.env["ZONDERQ_RELEASE_PRIVATE_KEY"] = str(other)
        result = self.check()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("does not match", result.stderr)

    def test_world_readable_private_key_is_refused(self):
        os.chmod(self.private, 0o644)
        result = self.check()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("mode 600", result.stderr)

    def test_existing_tag_on_other_commit_is_never_moved(self):
        # The x86_64 DisplayVersion (the Raspberry Pi 4 one sits under #if ZONDERQ_RPI4).
        info = (self.repo / "source/Core/KernelBuildInfo.cs").read_text()
        versions = re.findall(r'DisplayVersion = "([^"]+)";', info)
        version = [v for v in versions if not v.endswith("-rpi4")][0]
        subprocess.run(["git", "tag", version], cwd=self.repo, check=True)
        (self.repo / "README").write_text("next\n")
        for cmd in (["git", "add", "README"],
                    ["git", "-c", "user.name=t", "-c", "user.email=t@example.invalid",
                     "commit", "-q", "-m", "next"]):
            subprocess.run(cmd, cwd=self.repo, check=True, capture_output=True)
        result = self.check()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("already points at", result.stderr)


class BuildIntegrationContract(unittest.TestCase):
    def test_csproj_compiles_committed_public_key_and_can_require_it(self):
        self.assertIn('Name="ZonderqProvisionReleaseKey" BeforeTargets="CoreCompile"', CSPROJ)
        self.assertIn("keys/zonderq-release-ed25519.pub", CSPROJ)
        self.assertIn("'$(ZonderqRequireReleaseKey)' == 'true'", CSPROJ)
        # keys/ changes must mark the kernel stamp dirty, like source changes.
        self.assertIn("-- source Kernel.cs ZonderqOS.csproj keys", CSPROJ)

    def test_private_keys_are_gitignored(self):
        ignore = (ROOT / ".gitignore").read_text()
        self.assertIn("*.key", ignore)
        self.assertIn("*private*.pem", ignore)


if __name__ == "__main__":
    unittest.main()
