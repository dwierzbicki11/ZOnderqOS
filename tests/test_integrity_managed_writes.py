"""Contracts: every system writer of an IntegrityGuard-monitored file moves the
baseline through CaptureBeforeManagedWrite/RecordManagedWrite, so legitimate
account, ACL, settings, hostname and firewall changes do not raise integrity
alerts, while tampering made before a save is never laundered."""

import pathlib
import re
import unittest

REPO_ROOT = pathlib.Path(__file__).resolve().parent.parent
IG = "ZonderqOS.Security.IntegrityGuard"


def read(rel_path: str) -> str:
    return (REPO_ROOT / rel_path).read_text(encoding="utf-8")


def method_body(text: str, signature_prefix: str) -> str:
    idx = text.find(signature_prefix)
    if idx < 0:
        raise AssertionError(f"Signature not found: {signature_prefix}")
    brace = text.find("{", idx)
    depth = 0
    for pos in range(brace, len(text)):
        if text[pos] == "{":
            depth += 1
        elif text[pos] == "}":
            depth -= 1
            if depth == 0:
                return text[brace:pos + 1]
    raise AssertionError(f"Unbalanced body: {signature_prefix}")


class IntegrityManagedWriteContracts(unittest.TestCase):
    def setUp(self):
        self.guard = read("source/Security/IntegrityGuard.cs")

    def assert_captured_then_recorded(self, body: str, path_symbol: str, mode: int):
        capture = re.search(re.escape(IG) + r"\.CaptureBeforeManagedWrite\(" + path_symbol + r"\)", body)
        record = re.search(re.escape(IG) + r"\.RecordManagedWrite\(" + path_symbol + r", \w+, " + str(mode) + r"\)", body)
        self.assertIsNotNone(capture, f"{path_symbol}: no pre-write capture")
        self.assertIsNotNone(record, f"{path_symbol}: no RecordManagedWrite with mode {mode}")
        self.assertLess(capture.start(), record.start(), f"{path_symbol}: capture must precede record")

    def test_guard_exposes_managed_write_api(self):
        for sig in ("public static string CaptureBeforeManagedWrite(string path)",
                    "public static void RecordManagedWrite(string path, string hashBeforeWrite, int expectedPerms)",
                    "public static bool ShouldAdoptManagedWrite(string baselineHash, string hashBeforeWrite)"):
            self.assertIn(sig, self.guard)

    def test_tampering_is_not_laundered(self):
        body = method_body(self.guard, "public static void RecordManagedWrite(")
        self.assertIn("ShouldAdoptManagedWrite(rec.ExpectedHash, hashBeforeWrite)", body)
        self.assertIn("baseline left unchanged", body)
        policy = method_body(self.guard, "public static bool ShouldAdoptManagedWrite(")
        self.assertIn("hashBeforeWrite == null", policy)
        self.assertIn("Crypto.FixedTimeEquals(baselineHash, hashBeforeWrite)", policy)

    def test_no_acl_lookup_under_guard_lock(self):
        # PermissionManager calls RecordManagedWrite while holding its own lock;
        # IntegrityGuard must not take the locks in the opposite order.
        for sig in ("public static void ScanAll()", "public static void UpdateBaseline()",
                    "public static void RecordManagedWrite("):
            body = method_body(self.guard, sig)
            self.assertNotIn("PermissionManager.", body, sig)
        self.assertIn("Dictionary<string, int> aclModes = ReadAclModes();", method_body(self.guard, "public static void ScanAll()"))

    def test_absent_in_baseline_is_not_a_violation(self):
        body = method_body(self.guard, "public static void ScanAll()")
        self.assertIn("if (string.IsNullOrEmpty(rec.ExpectedHash))", body)

    def test_settings_expected_mode_matches_writer(self):
        self.assertIn('path == "/etc/zonderq/settings.conf") ? 600 : 644', self.guard)
        self.assertIn('"/etc/zonderq/settings.conf|root|600\\n"', read("source/Security/PermissionManager.cs"))

    def test_user_manager_writers(self):
        text = read("source/Security/UserManager.cs")
        self.assert_captured_then_recorded(method_body(text, "private static bool ReplaceShadowCredential("), "ShadowPath", 600)
        create = method_body(text, "public static bool CreateUser(")
        self.assert_captured_then_recorded(create, "ShadowPath", 600)
        self.assert_captured_then_recorded(create, "PasswdPath", 644)
        init = method_body(text, "public static void Initialize()")
        self.assertIn(IG + ".RecordManagedWrite(PasswdPath, string.Empty, 644)", init)
        self.assertIn(IG + ".RecordManagedWrite(ShadowPath, string.Empty, 600)", init)

    def test_acl_settings_hostname_firewall_writers(self):
        self.assert_captured_then_recorded(
            method_body(read("source/Security/PermissionManager.cs"), "private static void SaveAclLocked()"), "AclPath", 600)
        self.assert_captured_then_recorded(
            method_body(read("source/Core/SystemSettings.cs"), "public static bool Save()"), "SettingsPath", 600)
        self.assert_captured_then_recorded(
            method_body(read("source/Core/SystemIdentity.cs"), "public static bool SetHostname("), "HostnamePath", 644)
        self.assert_captured_then_recorded(
            method_body(read("source/Security/FirewallManager.cs"), "private static void SaveConfigLocked()"), "ConfigPath", 600)


if __name__ == "__main__":
    unittest.main()
