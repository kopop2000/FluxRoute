#!/usr/bin/env python3
"""Contract tests for files required by the installed FluxRoute application."""

from __future__ import annotations

import unittest
from pathlib import Path
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
INSTALLER = ROOT / "installer" / "FluxRoute.iss"
PROJECT = ROOT / "FluxRoute" / "FluxRoute.csproj"
UPDATE_POLICY = ROOT / "FluxRoute.Core" / "Services" / "AppUpdateCopyPolicy.cs"


class InstallerPayloadContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.installer_text = INSTALLER.read_text(encoding="utf-8")
        cls.project_root = ET.parse(PROJECT).getroot()
        cls.update_policy_text = UPDATE_POLICY.read_text(encoding="utf-8")

    def test_inno_installer_copies_all_adaptive_payload_directories(self) -> None:
        required_entries = {
            r'publish\\Resources\\Zapret2\\*': r'{app}\\Resources\\Zapret2',
            r'publish\\ChromeExtension\\*': r'{app}\\ChromeExtension',
            r'publish\\chrome-native-host\\*': r'{app}\\chrome-native-host',
        }

        for source_suffix, destination in required_entries.items():
            with self.subTest(source=source_suffix):
                matching_lines = [
                    line.strip()
                    for line in self.installer_text.splitlines()
                    if source_suffix in line
                ]
                self.assertEqual(len(matching_lines), 1)
                line = matching_lines[0]
                self.assertIn(f'DestDir: "{destination}"', line)
                self.assertIn("recursesubdirs", line)
                self.assertIn("createallsubdirs", line)
                self.assertNotIn("skipifsourcedoesntexist", line)

    def test_project_publishes_adaptive_resources_and_extension(self) -> None:
        content_items = [
            item
            for item in self.project_root.iter("Content")
        ]
        includes = {item.attrib.get("Include", "").replace("/", "\\").casefold()
                    for item in content_items}

        self.assertIn(r"resources\\zapret2\\**\\*", includes)
        self.assertIn(r"chromeextension\\**\\*", includes)

        for item in content_items:
            include = item.attrib.get("Include", "").casefold()
            if "resources\\zapret2" in include or "chromeextension" in include:
                self.assertTrue(
                    any(
                        child.tag.endswith("CopyToPublishDirectory")
                        and (child.text or "").strip() == "PreserveNewest"
                        for child in item
                    ),
                    msg=f"{include} is not copied to publish output",
                )

    def test_native_host_is_published_into_expected_directory(self) -> None:
        targets = {
            target.attrib.get("Name"): target
            for target in self.project_root.findall("Target")
        }
        self.assertIn("PublishChromeNativeHost", targets)
        publish_target = targets["PublishChromeNativeHost"]
        self.assertIn("chrome-native-host", ET.tostring(publish_target, encoding="unicode"))
        self.assertIn("FluxRoute.ChromeNativeHost.csproj", ET.tostring(publish_target, encoding="unicode"))

    def test_portable_updater_does_not_preserve_new_application_payload(self) -> None:
        preserved_block = self.update_policy_text.split("PreservedDirectories", 1)[1]
        preserved_block = preserved_block.split("];", 1)[0]
        self.assertNotIn('"Resources"', preserved_block)
        self.assertNotIn('"ChromeExtension"', preserved_block)
        self.assertNotIn('"chrome-native-host"', preserved_block)
        self.assertIn('"engine"', preserved_block)
        self.assertIn('"engine2"', preserved_block)
        self.assertIn('"mods"', preserved_block)


if __name__ == "__main__":
    unittest.main(verbosity=2)
