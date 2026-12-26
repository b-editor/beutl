using Beutl.Editor.Components.Helpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class SharedMediaDownloadMenuTests
{
    private static readonly string s_root = Path.GetPathRoot(Path.GetTempPath())!;
    private static readonly string s_separator = Path.DirectorySeparatorChar.ToString();

    private static string Join(params string[] names) => s_root + string.Join(s_separator, names);

    [Test]
    public void A_short_destination_is_shown_whole()
    {
        string path = Join("Media", "footage");

        Assert.That(SharedMediaDownloadMenu.FormatDestination(path), Is.EqualTo(path));
    }

    [Test]
    public void A_long_destination_keeps_its_first_folder_and_last_two_names()
    {
        string path = Join("Users", "someone-with-a-long-account-name", "Documents", "Beutl Media", "footage");

        Assert.That(
            SharedMediaDownloadMenu.FormatDestination(path),
            Is.EqualTo(Join("Users", "\u2026", "Beutl Media", "footage"))
        );
    }

    [Test]
    public void A_long_first_folder_is_dropped_too()
    {
        string path = Join("a-first-folder-whose-name-alone-fills-the-whole-menu-width", "x", "Beutl Media", "footage");

        Assert.That(
            SharedMediaDownloadMenu.FormatDestination(path),
            Is.EqualTo(Join("\u2026", "Beutl Media", "footage"))
        );
    }

    [Test]
    public void Japanese_names_count_as_wide()
    {
        // 41 characters, but as wide as about 66 Latin letters.
        string path = Join(
            "\u30E6\u30FC\u30B6\u30FC",
            "\u3068\u3066\u3082\u9577\u3044\u540D\u524D\u306E\u30D5\u30A9\u30EB\u30C0\u30FC",
            "\u30C9\u30AD\u30E5\u30E1\u30F3\u30C8",
            "Beutl Media",
            "\u7D20\u6750"
        );

        Assert.That(
            SharedMediaDownloadMenu.FormatDestination(path),
            Is.EqualTo(Join("\u30E6\u30FC\u30B6\u30FC", "\u2026", "Beutl Media", "\u7D20\u6750"))
        );
    }

    [Test]
    public void Destinations_whose_short_forms_match_keep_their_whole_paths()
    {
        string first = Join("Volumes", "External Drive A", "Projects", "Beutl Media", "footage");
        string second = Join("Volumes", "External Drive B", "Projects", "Beutl Media", "footage");
        string third = Join("Users", "someone-with-a-long-account-name", "Documents", "Beutl Media", "footage");

        Assert.That(
            SharedMediaDownloadMenu.FormatDestinations([first, second, third]),
            Is.EqualTo(new[] { first, second, Join("Users", "\u2026", "Beutl Media", "footage") })
        );
    }

    [Test]
    public void A_long_destination_with_two_names_is_shown_whole()
    {
        string path = Join("a-parent-folder-with-a-really-long-name-of-its-own", "footage");

        Assert.That(SharedMediaDownloadMenu.FormatDestination(path), Is.EqualTo(path));
    }
}
