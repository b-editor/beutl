from pathlib import Path
import tempfile
import unittest

import repair_apt_sources

OS_RELEASE = 'PRETTY_NAME="Ubuntu 26.04.1 LTS"\nVERSION_ID="26.04"\nVERSION_CODENAME=resolute\nID=ubuntu\n'


class RepairAptSourcesTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        self.sources = root / "ubuntu.sources"
        self.mirrors = root / "apt-mirrors.txt"
        self.os_release = root / "os-release"
        self.os_release.write_text(OS_RELEASE)

    def repair(self):
        return repair_apt_sources.repair(self.sources, self.mirrors, self.os_release)

    # The failure in #5517: the image's mirror list is there, its sources file is empty.
    def test_an_empty_file_reads_every_suite_from_the_mirror_list(self):
        self.sources.write_text("")
        self.mirrors.write_text("http://us-west-2.ec2.archive.ubuntu.com/ubuntu/\tpriority:1\n")

        self.assertTrue(self.repair())
        self.assertEqual(self.sources.read_text(), (
            "Types: deb\n"
            f"URIs: mirror+file:{self.mirrors}\n"
            "Suites: resolute resolute-updates resolute-backports resolute-security\n"
            "Components: main restricted universe multiverse\n"
            "Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg\n"))

    def test_an_empty_file_without_a_mirror_list_reads_the_main_archive(self):
        self.sources.write_text("")

        self.assertTrue(self.repair())
        self.assertIn("URIs: http://archive.ubuntu.com/ubuntu/\n", self.sources.read_text())

    def test_a_file_with_content_is_left_alone(self):
        self.sources.write_text("Types: deb\nURIs: mirror+file:/etc/apt/apt-mirrors.txt\n")
        self.mirrors.write_text("http://azure.archive.ubuntu.com/ubuntu/\tpriority:1\n")

        self.assertFalse(self.repair())
        self.assertEqual(self.sources.read_text(), "Types: deb\nURIs: mirror+file:/etc/apt/apt-mirrors.txt\n")

    # Ubuntu 22.04 keeps its sources in /etc/apt/sources.list.
    def test_an_image_without_the_file_gets_none(self):
        self.assertFalse(self.repair())
        self.assertFalse(self.sources.exists())

    def test_a_quoted_codename_is_read_without_its_quotes(self):
        self.assertEqual(repair_apt_sources.codename('VERSION_CODENAME="noble"\n'), "noble")

    def test_os_release_without_a_codename_fails(self):
        with self.assertRaises(ValueError):
            repair_apt_sources.codename('ID=ubuntu\nVERSION_CODENAME=\n')


if __name__ == "__main__":
    unittest.main()
