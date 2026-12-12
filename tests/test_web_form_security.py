#!/usr/bin/env python3
"""Security contracts for password-bearing browser form submissions."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1]
FORMS = (ROOT / "source/Web/WebForms.cs").read_text(encoding="utf-8")
FETCHER = (ROOT / "source/Web/WebFetcher.cs").read_text(encoding="utf-8")
BROWSER = (ROOT / "source/GUI/Application/WebBrowserApp.cs").read_text(encoding="utf-8")


class WebFormSecurityTests(unittest.TestCase):
    def test_password_forms_never_send_credentials_over_http_or_get(self):
        self.assertIn("if (hasPassword && !form.IsPost)", FORMS)
        self.assertIn("Password form fields cannot be submitted using GET.", FORMS)
        self.assertIn("if (containsPassword && !url.IsHttps)", FETCHER)
        self.assertIn("AllowInsecureHttp = !containsPassword", FETCHER)
        self.assertIn("WebFetcher.Load(url, postBody, cancel, postHadPassword)", BROWSER)
        self.assertIn("if (sub.HasPassword && !sub.Url.IsHttps)", BROWSER)


if __name__ == "__main__":
    unittest.main()
