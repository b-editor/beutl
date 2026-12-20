import json
import shutil
import tempfile
import unittest
from pathlib import Path

import verify


class VerifyTests(unittest.TestCase):
    def setUp(self):
        self.directory = Path(tempfile.mkdtemp(prefix='cef-host-verify-'))
        self.addCleanup(shutil.rmtree, self.directory, ignore_errors=True)
        self.runtimes = self.directory / 'runtimes'
        shutil.copytree(verify.ROOT / 'runtimes', self.runtimes)

    def test_the_checked_in_helpers_pass(self):
        self.assertEqual(verify.verify(), [])

    def test_a_binary_that_is_not_the_one_the_manifest_hashes_is_reported(self):
        binary = self.runtimes / 'linux-x64' / 'native' / 'Beutl.CefWorker.Helper'
        binary.write_bytes(binary.read_bytes() + b'\0')

        problems = verify.verify(self.runtimes)

        self.assertTrue(any('linux-x64' in p and 'manifest hashes' in p for p in problems), problems)

    def test_a_source_that_changed_after_the_binary_was_built_is_reported(self):
        manifest_path = self.runtimes / 'linux-arm64' / 'native' / 'manifest.json'
        manifest = json.loads(manifest_path.read_text(encoding='utf-8'))
        manifest['source']['sha256'] = '0' * 64
        manifest_path.write_text(json.dumps(manifest), encoding='utf-8')

        problems = verify.verify(self.runtimes)

        self.assertTrue(any('linux-arm64' in p and 'changed after the binary was built' in p for p in problems), problems)

    def test_a_binary_of_the_other_architecture_is_reported(self):
        arm = self.runtimes / 'linux-arm64' / 'native'
        x64 = self.runtimes / 'linux-x64' / 'native'
        shutil.copy2(arm / 'Beutl.CefWorker.Helper', x64 / 'Beutl.CefWorker.Helper')
        manifest_path = x64 / 'manifest.json'
        manifest = json.loads(manifest_path.read_text(encoding='utf-8'))
        manifest['sha256'] = verify.sha256(x64 / 'Beutl.CefWorker.Helper')
        manifest_path.write_text(json.dumps(manifest), encoding='utf-8')

        problems = verify.verify(self.runtimes)

        self.assertTrue(any('linux-x64' in p and 'expected ELF for x64' in p for p in problems), problems)

    def test_a_missing_runtime_is_reported(self):
        shutil.rmtree(self.runtimes / 'linux-arm64')

        problems = verify.verify(self.runtimes)

        self.assertTrue(any('linux-arm64' in p and 'missing' in p for p in problems), problems)


if __name__ == '__main__':
    unittest.main()
