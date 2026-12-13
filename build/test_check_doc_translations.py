import shutil
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import check_doc_translations as check


class CommittedDocumentsTests(unittest.TestCase):
    def test_translations_match_the_ui_languages(self):
        self.assertEqual(check.verify(check.ROOT), [])


class VerifyTests(unittest.TestCase):
    def setUp(self):
        self._directory = tempfile.TemporaryDirectory()
        self.root = Path(self._directory.name)
        extras = mock.patch.dict(check.EXTRA_DOCUMENTS, {"tr": ("README.md",)}, clear=True)
        extras.start()
        self.addCleanup(extras.stop)
        self.write(
            check.LOCALIZE_SERVICE,
            'private static readonly string[] s_supported =\n[\n    "en-US",\n    "ja-JP",\n];\n',
        )
        for culture in ("en-US", "ja-JP"):
            for document in check.DOCUMENTS:
                self.write(check.document_path(culture, document), "# Title\n\nBody\n")
        self.write(check.document_path("tr", "README.md"), "# Title\n\nBody\n")
        check.fix_switchers(self.root)

    def tearDown(self):
        self._directory.cleanup()

    def write(self, path, text):
        path = self.root / path
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def test_fixed_switchers_pass(self):
        self.assertEqual(check.verify(self.root), [])
        lines = (self.root / "docs/i18n/ja-JP/README.md").read_text(encoding="utf-8").splitlines()
        self.assertEqual(lines[2], "[English](../../../README.md) / __日本語__ / [Türkçe](../tr/README.md)")
        lines = (self.root / "docs/i18n/ja-JP/CONTRIBUTING.md").read_text(encoding="utf-8").splitlines()
        self.assertEqual(lines[2], "[English](../../../CONTRIBUTING.md) / __日本語__")

    def test_a_missing_translation_is_reported(self):
        (self.root / "docs/i18n/ja-JP/CONTRIBUTING.md").unlink()
        self.assertEqual(check.verify(self.root), ["docs/i18n/ja-JP/CONTRIBUTING.md: missing"])

    def test_a_language_the_ui_lacks_is_reported(self):
        shutil.copytree(self.root / "docs/i18n/ja-JP", self.root / "docs/i18n/de")
        self.assertIn("docs/i18n/de: not a UI language (src/Beutl.Language/LocalizeService.cs)", check.verify(self.root))

    def test_a_translation_at_the_root_is_reported(self):
        self.write("README.de.md", "# Title\n")
        self.assertIn("README.de.md: translations belong in docs/i18n/<culture>/README.md", check.verify(self.root))

    def test_a_stale_switcher_is_reported(self):
        self.write("README.md", "# Title\n\n__English__ / [Japanese](README.ja.md)\n")
        problems = check.verify(self.root)
        self.assertEqual(len(problems), 1)
        self.assertTrue(problems[0].startswith("README.md: the language switcher"))

    def test_a_culture_without_a_native_name_is_reported(self):
        self.write(check.LOCALIZE_SERVICE, 's_supported = [ "en-US", "xx-YY" ];')
        self.assertEqual(len(check.verify(self.root)), 1)


if __name__ == "__main__":
    unittest.main()
