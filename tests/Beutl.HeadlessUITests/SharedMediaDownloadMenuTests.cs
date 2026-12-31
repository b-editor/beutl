using Beutl.Editor.Components.Helpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class SharedMediaDownloadMenuTests
{
    private static readonly string s_root = Path.GetPathRoot(Path.GetTempPath())!;
    private static readonly string s_separator = Path.DirectorySeparatorChar.ToString();

    private static string Join(params string[] names) => s_root + string.Join(s_separator, names);

    [TestCase("Media")]
    [TestCase("a-parent-folder-with-a-really-long-name-of-its-own")]
    public void A_destination_that_fits_is_shown_whole(string folder)
    {
        string path = Join(folder, "footage");

        Assert.That(SharedMediaDownloadMenu.FormatDestination(path), Is.EqualTo(path));
    }

    [TestCase("Users", "someone-with-a-long-account-name", "Documents", "footage")]
    [TestCase("\u30E6\u30FC\u30B6\u30FC",
        "\u3068\u3066\u3082\u9577\u3044\u540D\u524D\u306E\u30D5\u30A9\u30EB\u30C0\u30FC",
        "\u30C9\u30AD\u30E5\u30E1\u30F3\u30C8", "\u7D20\u6750")] // Japanese names count as wide
    public void A_long_destination_keeps_its_first_folder_and_last_two_names(
        string first, string second, string third, string last)
    {
        string path = Join(first, second, third, "Beutl Media", last);

        Assert.That(SharedMediaDownloadMenu.FormatDestination(path),
            Is.EqualTo(Join(first, "\u2026", "Beutl Media", last)));
    }

    [Test]
    public void A_long_first_folder_is_dropped_too()
    {
        string path = Join("a-first-folder-whose-name-alone-fills-the-whole-menu-width", "x", "Beutl Media", "footage");

        Assert.That(SharedMediaDownloadMenu.FormatDestination(path),
            Is.EqualTo(Join("\u2026", "Beutl Media", "footage")));
    }

    [Test]
    public void Destinations_whose_short_forms_match_keep_their_whole_paths()
    {
        string first = Join("Volumes", "External Drive A", "Projects", "Beutl Media", "footage");
        string second = Join("Volumes", "External Drive B", "Projects", "Beutl Media", "footage");
        string third = Join("Users", "someone-with-a-long-account-name", "Documents", "Beutl Media", "footage");

        Assert.That(SharedMediaDownloadMenu.FormatDestinations([first, second, third]), Is.EqualTo(new[]
        {
            first,
            second,
            Join("Users", "\u2026", "Beutl Media", "footage"),
        }));
    }
}
