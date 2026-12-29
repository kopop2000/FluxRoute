#!/usr/bin/env python3
"""Validate the actual self-contained win-x64 publish directory before upload."""

from __future__ import annotations

import hashlib
import json
import sys
import unittest
from pathlib import Path


class PublishedAdaptivePayloadTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        if len(sys.argv) != 2:
            raise RuntimeError("Usage: python validate_published_payload.py <publish-directory>")
        cls.publish_root = Path(sys.argv[1]).resolve()
        if not cls.publish_root.is_dir():
            raise RuntimeError(f"Publish directory does not exist: {cls.publish_root}")

    def test_required_application_and_adaptive_files_are_published(self) -> None:
        required_files = (
            "FluxRoute.exe",
            "Resources/Zapret2/igareck-catalogue.json",
            "Resources/Zapret2/Igareck_ActualTLS_20261023_public_v1.lua",
            "Resources/Zapret2/THIRD_PARTY_NOTICES.md",
            "ChromeExtension/manifest.json",
            "ChromeExtension/background.js",
            "ChromeExtension/content.js",
            "chrome-native-host/FluxRoute.ChromeNativeHost.exe",
        )
        missing = [
            relative
            for relative in required_files
            if not (self.publish_root / relative).is_file()
        ]
        self.assertEqual(
            missing,
            [],
            msg=f"Published artifact is incomplete. Missing: {', '.join(missing)}",
        )

    def test_published_recipe_catalogue_is_parseable_and_complete(self) -> None:
        catalogue_path = self.publish_root / "Resources/Zapret2/igareck-catalogue.json"
        catalogue = json.loads(catalogue_path.read_text(encoding="utf-8"))
        info = catalogue.get("CatalogueInfo", {})
        self.assertEqual(info.get("Schema"), "igareck.tls.catalogue.v1")
        self.assertEqual(info.get("Version"), "20261023_public_v1")
        self.assertEqual(info.get("ProfileCount"), 484)
        self.assertEqual(info.get("FamilyCount"), 23)


    def test_published_recipe_catalogue_matches_runtime_sha256_pin(self) -> None:
        catalogue_path = self.publish_root / "Resources/Zapret2/igareck-catalogue.json"
        actual = hashlib.sha256(catalogue_path.read_bytes()).hexdigest()
        expected = "6790030c69ab74255003e4c7e5a331edb3bb6d5dfac4efaf3bfb004dc358d029"
        self.assertEqual(actual, expected, msg="Published recipe catalogue bytes differ from the runtime SHA-256 pin.")

    def test_published_actual_tls_guard_matches_runtime_sha256_pin(self) -> None:
        guard_path = self.publish_root / "Resources/Zapret2/Igareck_ActualTLS_20261023_public_v1.lua"
        actual = hashlib.sha256(guard_path.read_bytes()).hexdigest()
        expected = "314f436bdd9a0e93a857452019f0d2ddd8a40a43deec42a9357f6a9f35c96e9e"
        self.assertEqual(actual, expected, msg="Published ActualTLS guard bytes differ from the runtime SHA-256 pin.")

    def test_published_chrome_extension_uses_native_messaging(self) -> None:
        manifest_path = self.publish_root / "ChromeExtension/manifest.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        self.assertEqual(manifest.get("manifest_version"), 3)
        self.assertIn("nativeMessaging", manifest.get("permissions", []))


if __name__ == "__main__":
    unittest.main(argv=[sys.argv[0]], verbosity=2)
