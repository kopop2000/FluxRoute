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
MAIN_VIEW_MODEL = ROOT / "FluxRoute" / "ViewModels" / "MainViewModel.cs"
UPDATES_VIEW_MODEL = ROOT / "FluxRoute" / "ViewModels" / "UpdatesViewModel.cs"
ADAPTIVE_JOURNAL = ROOT / "FluxRoute" / "Services" / "AdaptiveOptimizationJournal.cs"
ADAPTIVE_SERVICE = ROOT / "FluxRoute" / "Services" / "Zapret2AdaptiveOptimizationService.cs"
ADAPTIVE_PROBE_RUNNER = ROOT / "FluxRoute" / "Services" / "Zapret2AdaptiveProbeRunner.cs"
YOUTUBE_LAB_PAGE = ROOT / "FluxRoute" / "Views" / "Tabs" / "YouTubeLabPage.xaml"


class InstallerPayloadContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.installer_text = INSTALLER.read_text(encoding="utf-8")
        cls.project_root = ET.parse(PROJECT).getroot()
        cls.update_policy_text = UPDATE_POLICY.read_text(encoding="utf-8")
        cls.main_view_model_text = MAIN_VIEW_MODEL.read_text(encoding="utf-8")
        cls.updates_view_model_text = UPDATES_VIEW_MODEL.read_text(encoding="utf-8")
        cls.adaptive_journal_text = ADAPTIVE_JOURNAL.read_text(encoding="utf-8")
        cls.adaptive_service_text = ADAPTIVE_SERVICE.read_text(encoding="utf-8")
        cls.adaptive_probe_runner_text = ADAPTIVE_PROBE_RUNNER.read_text(encoding="utf-8")
        cls.youtube_lab_page_text = YOUTUBE_LAB_PAGE.read_text(encoding="utf-8")

    def test_inno_installer_copies_all_adaptive_payload_directories(self) -> None:
        required_entries = {
            r'publish\Resources\Zapret2\*': r'{app}\Resources\Zapret2',
            r'publish\ChromeExtension\*': r'{app}\ChromeExtension',
            r'publish\chrome-native-host\*': r'{app}\chrome-native-host',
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
        content_items = list(self.project_root.iter("Content"))
        includes = {
            item.attrib.get("Include", "").replace("/", chr(92)).casefold()
            for item in content_items
        }

        self.assertIn(r"resources\zapret2\**\*", includes)
        self.assertIn(r"chromeextension\**\*", includes)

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
        target_xml = ET.tostring(publish_target, encoding="unicode")
        self.assertIn("chrome-native-host", target_xml)
        self.assertIn("FluxRoute.ChromeNativeHost.csproj", target_xml)

    def test_portable_updater_does_not_preserve_new_application_payload(self) -> None:
        preserved_block = self.update_policy_text.split("PreservedDirectories", 1)[1]
        preserved_block = preserved_block.split("];", 1)[0]
        self.assertNotIn('"Resources"', preserved_block)
        self.assertNotIn('"ChromeExtension"', preserved_block)
        self.assertNotIn('"chrome-native-host"', preserved_block)
        self.assertIn('"engine"', preserved_block)
        self.assertIn('"engine2"', preserved_block)
        self.assertIn('"mods"', preserved_block)

    def test_missing_legacy_engine_never_triggers_flowseal_download_on_startup(self) -> None:
        self.assertNotIn("AutoDownloadEngineAsync", self.main_view_model_text)
        self.assertNotIn("AutoDownloadEngineAsync", self.updates_view_model_text)
        self.assertNotIn("IsDownloadingEngine", self.main_view_model_text)
        self.assertNotIn("EngineDownloadStatus", self.main_view_model_text)
        self.assertIn("if (Updates.HasLegacyEngine)", self.main_view_model_text)
        self.assertIn("if (!_getAutoUpdateEnabled() || !HasLegacyEngine) return;", self.updates_view_model_text)
        self.assertIn("YouTube Adaptive Lab", self.main_view_model_text)

    def test_youtube_lab_progress_bars_use_one_way_read_only_bindings(self) -> None:
        root = ET.fromstring(self.youtube_lab_page_text)
        progress_bar_tag = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}ProgressBar"
        progress_bars = list(root.iter(progress_bar_tag))
        self.assertGreaterEqual(len(progress_bars), 2)

        for index, progress_bar in enumerate(progress_bars):
            with self.subTest(progress_bar=index):
                value_binding = progress_bar.attrib.get("Value", "")
                self.assertIn("{Binding ", value_binding)
                self.assertIn("Mode=OneWay", value_binding)

    def test_adaptive_run_writes_durable_readable_structured_and_probe_logs(self) -> None:
        self.assertIn('Path.Combine(directory, "run.log")', self.adaptive_journal_text)
        self.assertIn('Path.Combine(directory, "events.jsonl")', self.adaptive_journal_text)
        self.assertIn('"adaptive-logs"', self.adaptive_journal_text)
        self.assertIn("FlushAsync(cancellationToken)", self.adaptive_journal_text)

        self.assertIn('"adaptive-results"', self.adaptive_service_text)
        self.assertIn('"latest-run.json"', self.adaptive_service_text)
        self.assertIn('"best-recipe.json"', self.adaptive_service_text)
        self.assertIn('"RESULT.txt"', self.adaptive_service_text)

        for suffix in ("_probe.json", "_preflight.log", "_winws2.log"):
            with self.subTest(suffix=suffix):
                self.assertIn(suffix, self.adaptive_probe_runner_text)


if __name__ == "__main__":
    unittest.main(verbosity=2)
