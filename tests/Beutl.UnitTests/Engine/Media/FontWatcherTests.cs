using System.Diagnostics;
using Beutl.Configuration;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Media;

// The watcher on the real file system, as each platform reports changes in its own way.
public class FontWatcherTests
{
    private static readonly TimeSpan s_debounce = TimeSpan.FromMilliseconds(50);
    private string _root = null!;

    [SetUp]
    public void CreateRoot() => _root = Directory.CreateTempSubdirectory("beutl-font-watcher-").FullName;

    [TearDown]
    public void DeleteRoot() => Directory.Delete(_root, true);

    [Test]
    public async Task AProjectsFontsFollowTheirFiles()
    {
        FontManager project = TestFontFiles.CreateManager().Fork();
        project.LoadProjectFonts(new Project { Uri = new Uri(Path.Combine(_root, "project.bep")) });
        string resources = Path.Combine(_root, "resources");
        string fonts = Path.Combine(resources, "fonts");
        using var watcher = new FontWatcher(project, null, s_debounce);

        // Neither the folder nor the one above it exists yet.
        string file = TestFontFiles.WriteVariable(Path.Combine(fonts, "variable.ttf"), 0x00010000);
        await WaitForRevision(project, 0x00010000);

        TestFontFiles.WriteVariable(file, 0x00020000);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        await WaitForRevision(project, 0x00020000);

        // An archive with folders of its own, unpacked there.
        File.Delete(file);
        await WaitFor(() => !project.IsRegistered(TestFontFiles.Variable), "The deleted font is still registered.");
        TestFontFiles.WriteVariable(Path.Combine(fonts, "Family", "static", "variable.ttf"), 0x00030000);
        await WaitForRevision(project, 0x00030000);

        Directory.Delete(resources, true);
        await WaitFor(() => !project.IsRegistered(TestFontFiles.Variable), "The fonts outlived their folder.");
        TestFontFiles.WriteVariable(file, 0x00040000);
        await WaitForRevision(project, 0x00040000);
    }

    [Test]
    public async Task InstalledFontsFollowTheFoldersOfTheSettings()
    {
        var configuration = new FontConfig();
        configuration.FontDirectories.Clear();
        var fonts = new FontManager(configuration);
        string folder = Path.Combine(_root, "fonts");
        using var watcher = new FontWatcher(fonts, configuration, s_debounce);

        configuration.FontDirectories.Add(folder);
        TestFontFiles.WriteVariable(Path.Combine(folder, "variable.ttf"), 0x00010000);
        await WaitForRevision(fonts, 0x00010000);

        configuration.FontDirectories.Remove(folder);
        await WaitFor(
            () => !fonts.IsRegistered(TestFontFiles.Variable),
            "The fonts of the removed folder are still registered."
        );
    }

    [Test]
    public async Task ADisposedWatcherLeavesTheFontsAlone()
    {
        FontManager project = TestFontFiles.CreateManager().Fork();
        project.LoadProjectFonts(new Project { Uri = new Uri(Path.Combine(_root, "project.bep")) });
        string file = Path.Combine(_root, "resources", "fonts", "variable.ttf");
        using (new FontWatcher(project, null, s_debounce))
        {
            TestFontFiles.WriteVariable(file, 0x00010000);
            await WaitForRevision(project, 0x00010000);
        }

        // A render that captured the fonts of a closed project keeps them when its files go.
        File.Delete(file);
        await Task.Delay(s_debounce * 10);
        Assert.That(TestFontFiles.VariableRevision(project), Is.EqualTo(0x00010000));
    }

    private static Task WaitForRevision(FontManager fonts, uint revision) =>
        WaitFor(
            () => fonts.IsRegistered(TestFontFiles.Variable) && TestFontFiles.VariableRevision(fonts) == revision,
            $"The font with revision 0x{revision:X8} was not read."
        );

    private static async Task WaitFor(Func<bool> condition, string message)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.That(Stopwatch.GetElapsedTime(start), Is.LessThan(TimeSpan.FromSeconds(20)), message);
            await Task.Delay(20);
        }
    }
}
