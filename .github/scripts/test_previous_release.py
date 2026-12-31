import unittest

from previous_release import previous

PUBLISHED = ["matting-models-2", "matting-models-1", "v2.0.0-preview.24", "v2.0.0-preview.9", "v2.0.0-preview.10",
             "v1.1.0", "v1.0.7", "v1.0.0", "v1.0.0-preview.4"]


class PreviousReleaseTests(unittest.TestCase):
    def test_other_releases_are_left_out(self):
        self.assertEqual(previous("v2.0.0-preview.25", PUBLISHED), "v2.0.0-preview.24")

    def test_versions_are_compared_as_numbers(self):
        self.assertEqual(previous("v2.0.0-preview.11", PUBLISHED), "v2.0.0-preview.10")

    def test_a_patch_follows_its_own_line(self):
        self.assertEqual(previous("v1.1.1", PUBLISHED), "v1.1.0")
        self.assertEqual(previous("v2.0.0-preview.25", ["v1.1.1", *PUBLISHED]), "v2.0.0-preview.24")

    def test_a_version_follows_its_last_preview(self):
        self.assertEqual(previous("v2.0.0", PUBLISHED), "v2.0.0-preview.24")

    def test_the_new_release_itself_is_not_the_previous_one(self):
        self.assertEqual(previous("v2.0.0-preview.24", PUBLISHED), "v2.0.0-preview.10")

    def test_nothing_without_an_earlier_version(self):
        self.assertEqual(previous("v0.0.1", PUBLISHED), "")
        self.assertEqual(previous("main", PUBLISHED), "")


if __name__ == "__main__":
    unittest.main()
