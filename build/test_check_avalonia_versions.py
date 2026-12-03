import tempfile
import unittest
from pathlib import Path

import check_avalonia_versions as check


class VerifyTests(unittest.TestCase):
    def setUp(self):
        self._directory = tempfile.TemporaryDirectory()
        self.root = Path(self._directory.name)

    def tearDown(self):
        self._directory.cleanup()

    def verify(self, **pins):
        items = "".join(f'<PackageVersion Include="{name.replace("_", ".")}" Version="{version}" />'
                        for name, version in pins.items())
        (self.root / check.PINS).write_text(f"<Project><ItemGroup>{items}</ItemGroup></Project>",
                                            encoding="utf-8-sig")
        return check.verify(self.root)

    def test_one_version_for_the_whole_release_holds(self):
        self.assertEqual(self.verify(Avalonia="12.2.1", Avalonia_Desktop="12.2.1", Avalonia_Skia="12.2.1"), [])

    def test_a_package_left_a_release_behind_is_named(self):
        self.assertEqual(
            self.verify(Avalonia="12.2.1", Avalonia_Desktop="12.2.0", Avalonia_Themes_Fluent="12.2.0",
                        Avalonia_Skia="12.2.1"),
            ["Avalonia.Desktop is pinned to 12.2.0, but Avalonia is pinned to 12.2.1",
             "Avalonia.Themes.Fluent is pinned to 12.2.0, but Avalonia is pinned to 12.2.1"])

    def test_a_package_with_versions_of_its_own_does_not_count(self):
        self.assertEqual(self.verify(Avalonia="12.2.1", Avalonia_Controls_DataGrid="12.1.2", Dock_Avalonia="12.2.0"),
                         [])

    def test_a_file_without_the_core_package_is_reported(self):
        self.assertEqual(self.verify(Avalonia_Desktop="12.2.1"), ["Directory.Packages.props does not pin Avalonia"])


class CommittedPinsTests(unittest.TestCase):
    def test_the_committed_pins_share_one_version(self):
        self.assertEqual(check.verify(check.ROOT), [])
