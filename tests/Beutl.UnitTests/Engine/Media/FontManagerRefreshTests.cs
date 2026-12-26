using System.Runtime.Versioning;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media;

// Fonts that are added, replaced and deleted while the process runs.
public class FontManagerRefreshTests
{
    private string _root = null!;
    private string _installed = null!;

    [SetUp]
    public void CreateRoot()
    {
        _root = Directory.CreateTempSubdirectory("beutl-font-refresh-").FullName;
        _installed = Directory.CreateDirectory(Path.Combine(_root, "installed")).FullName;
    }

    [TearDown]
    public void DeleteRoot()
    {
        // The fonts a manager starts with are mapped, which holds their files on Windows.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Directory.Delete(_root, true);
    }

    [Test]
    public void AnAddedFontJoinsItsFamilyAndTheOtherFacesStay()
    {
        Install("Roboto-Regular.ttf");
        FontManager fonts = TestFontFiles.CreateManager(_installed);
        SKTypeface regular = Resolve(fonts, FontWeight.Regular);
        long revision = fonts.Revision;

        Install("Roboto-Medium.ttf");
        Assert.That(fonts.Refresh(), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(fonts.Revision, Is.GreaterThan(revision));
            Assert.That(
                fonts.GetTypefaces(TestFontFiles.Roboto).Select(face => face.Weight),
                Is.EquivalentTo(new[] { FontWeight.Regular, FontWeight.Medium })
            );
            Assert.That(Resolve(fonts, FontWeight.Regular), Is.SameAs(regular));
            Assert.That(Resolve(fonts, FontWeight.Medium).FontWeight, Is.EqualTo((int)FontWeight.Medium));
        });

        // Nothing has changed since, so no text is laid out again.
        revision = fonts.Revision;
        Assert.That(fonts.Refresh(), Is.False);
        Assert.That(fonts.Revision, Is.EqualTo(revision));
    }

    [Test]
    public void ADeletedFontIsDroppedButStaysWithWhatHoldsIt()
    {
        FontManager fonts = TestFontFiles.CreateManager(_installed);
        string medium = Install("Roboto-Medium.ttf");
        string variable = TestFontFiles.WriteVariable(Path.Combine(_installed, "family", "variable.ttf"), 0x00010000);
        Assert.That(fonts.Refresh(), Is.True);
        SKTypeface face = fonts.ResolveSkia(new Typeface(TestFontFiles.Variable));

        File.Delete(variable);
        Assert.That(fonts.Refresh(), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(fonts.IsRegistered(TestFontFiles.Variable), Is.False);
            Assert.That(fonts.FontFamilies, Does.Not.Contain(TestFontFiles.Variable));
            Assert.That(fonts.GetTypefaces(TestFontFiles.Variable), Is.Empty);
            Assert.That(fonts.IsRegistered(TestFontFiles.Roboto), Is.True);
            Assert.That(TestFontFiles.Revision(face), Is.EqualTo(0x00010000));
        });

        // A family goes with its last file.
        File.Delete(medium);
        Assert.That(fonts.Refresh(), Is.True);
        Assert.That(fonts.IsRegistered(TestFontFiles.Roboto), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AReplacedFontIsReadAgain(bool installedAtStartup)
    {
        if (installedAtStartup && OperatingSystem.IsWindows())
            Assert.Ignore("Windows lets nobody write to a mapped file.");

        string file = Path.Combine(_installed, "variable.ttf");
        if (installedAtStartup)
            TestFontFiles.WriteVariable(file, 0x00010000);
        FontManager fonts = TestFontFiles.CreateManager(_installed);
        if (!installedAtStartup)
            TestFontFiles.WriteVariable(file, 0x00010000);
        Assert.That(fonts.Refresh(), Is.EqualTo(!installedAtStartup));
        Assert.That(TestFontFiles.VariableRevision(fonts), Is.EqualTo(0x00010000));

        // As a download over the old file does. Its size stays the same, and the time is set for coarse file systems.
        TestFontFiles.WriteVariable(file, 0x00020000);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        Assert.That(fonts.Refresh(), Is.True);

        Assert.That(TestFontFiles.VariableRevision(fonts), Is.EqualTo(0x00020000));
    }

    [Test]
    public void AFontStillBeingWrittenIsReadOnceItIsComplete()
    {
        FontManager fonts = TestFontFiles.CreateManager(_installed);
        long revision = fonts.Revision;
        byte[] font = TestFontFiles.Read("Roboto-Regular.ttf");
        string file = Path.Combine(_installed, "Roboto.ttf");

        File.WriteAllBytes(file, font[..100]);
        Assert.That(fonts.Refresh(), Is.False, "Nothing can be drawn with the part that is there.");
        Assert.That(fonts.Revision, Is.EqualTo(revision));

        File.WriteAllBytes(file, font);
        Assert.That(fonts.Refresh(), Is.True);
        Assert.That(fonts.IsRegistered(TestFontFiles.Roboto), Is.True);
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public void AFontThatCouldNotBeReadIsTriedAgain()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
            Assert.Ignore("The file has to be unreadable to this user.");

        FontManager fonts = TestFontFiles.CreateManager(_installed);
        string file = Install("Roboto-Regular.ttf");
        UnixFileMode mode = File.GetUnixFileMode(file);
        File.SetUnixFileMode(file, UnixFileMode.None);
        Assert.That(fonts.Refresh(), Is.False);

        // Neither the size nor the time tells that it can be read now.
        File.SetUnixFileMode(file, mode);
        Assert.That(fonts.Refresh(), Is.True);
        Assert.That(fonts.IsRegistered(TestFontFiles.Roboto), Is.True);
    }

    [Test]
    public void ACollectionAddedLaterRegistersEveryFace()
    {
        FontManager fonts = TestFontFiles.CreateManager(_installed);

        File.WriteAllBytes(
            Path.Combine(_installed, "families.ttc"),
            FontCollectionTests.CreateCollection("Roboto-Regular.ttf", "BeutlTestVariable.ttf")
        );
        Assert.That(fonts.Refresh(), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(fonts.FontFamilies, Is.SupersetOf(new[] { TestFontFiles.Roboto, TestFontFiles.Variable }));
            Assert.That(fonts.TryResolveSkia(new Typeface(TestFontFiles.Variable), out SKTypeface face), Is.True);
            Assert.That(face.FamilyName, Is.EqualTo(TestFontFiles.Variable.Name));
        });
    }

    // A new face of a family that is already registered leaves IsRegistered as it was, so only Revision tells.
    [Test]
    public void AFaceAddedToARegisteredFamilyChangesTheRevision()
    {
        Install("Roboto-Regular.ttf");
        FontManager fonts = TestFontFiles.CreateManager(_installed);
        FontManager fork = fonts.Fork();
        long revision = fonts.Revision;
        long forkRevision = fork.Revision;

        using (Stream stream = TestFontFiles.Open("Roboto-Medium.ttf"))
            fork.AddFont(stream);

        Assert.Multiple(() =>
        {
            Assert.That(fonts.Revision, Is.GreaterThan(revision));
            Assert.That(fork.Revision, Is.GreaterThan(forkRevision));
            Assert.That(fonts.GetTypefaces(TestFontFiles.Roboto), Has.Length.EqualTo(2));
        });

        // The same face again changes nothing.
        revision = fonts.Revision;
        using (Stream stream = TestFontFiles.Open("Roboto-Medium.ttf"))
            fonts.AddFont(stream);
        Assert.That(fonts.Revision, Is.EqualTo(revision));
    }

    [Test]
    public void FontsThatCameFromNoFileStay()
    {
        FontManager fonts = TestFontFiles.CreateManager(_installed);
        using (Stream stream = TestFontFiles.Open("Roboto-Regular.ttf"))
            fonts.AddFont(stream);
        SKTypeface added = Resolve(fonts, FontWeight.Regular);

        string medium = Install("Roboto-Medium.ttf");
        Assert.That(fonts.Refresh(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(Resolve(fonts, FontWeight.Regular), Is.SameAs(added));
            Assert.That(Resolve(fonts, FontWeight.Medium).FontWeight, Is.EqualTo((int)FontWeight.Medium));
        });

        File.Delete(medium);
        Assert.That(fonts.Refresh(), Is.True);
        Assert.That(fonts.GetTypefaces(TestFontFiles.Roboto), Has.Length.EqualTo(1));
        Assert.That(Resolve(fonts, FontWeight.Medium), Is.SameAs(added));
    }

    // Noto Sans JP, say, which Beutl bundles in some weights and a user installs in more.
    [Test]
    public void ABundledFamilyGainsAndLosesInstalledWeights()
    {
        FontManager fonts = TestFontFiles.CreateManager(_installed);
        int opens = 0;
        fonts.RegisterFont(new Typeface(TestFontFiles.Roboto), () =>
        {
            opens++;
            return TestFontFiles.Open("Roboto-Regular.ttf");
        });

        string medium = Install("Roboto-Medium.ttf");
        Assert.That(fonts.Refresh(), Is.True);
        Assert.That(opens, Is.Zero, "The bundled face is opened when text needs it.");
        SKTypeface regular = Resolve(fonts, FontWeight.Regular);
        Assert.Multiple(() =>
        {
            Assert.That(regular.FontWeight, Is.EqualTo((int)FontWeight.Regular));
            Assert.That(Resolve(fonts, FontWeight.Medium).FontWeight, Is.EqualTo((int)FontWeight.Medium));
        });

        File.Delete(medium);
        Assert.That(fonts.Refresh(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(Resolve(fonts, FontWeight.Regular), Is.SameAs(regular));
            Assert.That(Resolve(fonts, FontWeight.Medium), Is.SameAs(regular));
            Assert.That(opens, Is.EqualTo(1));
        });
    }

    [Test]
    public void TheFoldersCanChange()
    {
        Install("Roboto-Regular.ttf");
        string other = Path.Combine(_root, "other");
        TestFontFiles.WriteVariable(Path.Combine(other, "variable.ttf"), 0x00010000);
        FontManager fonts = TestFontFiles.CreateManager(_installed);
        FontManager project = fonts.Fork();

        // Twice, and once more through the folder above, as settings can hold them.
        fonts.SetFontDirectories([other, other, _root]);
        Assert.That(project.Refresh(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(project.IsRegistered(TestFontFiles.Variable), Is.True);
            Assert.That(project.IsRegistered(TestFontFiles.Roboto), Is.True);
            Assert.That(project.FontDirectories.Take(3), Is.EqualTo(new[] { other, other, _root }));
        });

        fonts.SetFontDirectories([_installed]);
        Assert.That(project.Refresh(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(project.IsRegistered(TestFontFiles.Variable), Is.False);
            Assert.That(project.IsRegistered(TestFontFiles.Roboto), Is.True);
        });
    }

    [Test]
    public void ASceneFollowsTheFolderOfItsProject()
    {
        FontManager host = TestFontFiles.CreateManager();
        FontManager project = host.Fork();
        FontManager sibling = host.Fork();
        string fonts = LoadProject(project, "project");
        LoadProject(sibling, "sibling");
        FontManager scene = project.Fork();
        long siblingRevision = sibling.Revision;
        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(fonts), Is.False);
            Assert.That(scene.ProjectFontsDirectory, Is.EqualTo(fonts));
            Assert.That(host.ProjectFontsDirectory, Is.Null);
        });

        // Downloaded into a folder that did not exist when the project was opened.
        string file = TestFontFiles.WriteVariable(Path.Combine(fonts, "variable.ttf"), 0x00010000);
        Assert.That(scene.Refresh(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(TestFontFiles.VariableRevision(scene), Is.EqualTo(0x00010000));
            Assert.That(host.IsRegistered(TestFontFiles.Variable), Is.False);
            Assert.That(sibling.Revision, Is.EqualTo(siblingRevision));
        });

        // The same font again draws the same.
        long revision = scene.Revision;
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        Assert.That(scene.Refresh(), Is.False);
        Assert.That(scene.Revision, Is.EqualTo(revision));

        TestFontFiles.WriteVariable(file, 0x00020000);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(10));
        Assert.That(scene.Refresh(), Is.True);
        Assert.That(TestFontFiles.VariableRevision(scene), Is.EqualTo(0x00020000));

        Directory.Delete(fonts, true);
        Assert.That(scene.Refresh(), Is.True);
        Assert.That(scene.IsRegistered(TestFontFiles.Variable), Is.False);
    }

    // As with a drive that was ejected, or a share that is gone until the computer is awake again.
    [Test]
    public void FontsStayWhileTheirFolderIsAway([Values] bool trailingSeparator)
    {
        FontManager host = TestFontFiles.CreateManager(
            trailingSeparator ? _installed + Path.DirectorySeparatorChar : _installed
        );
        Install("Roboto-Regular.ttf");
        FontManager project = host.Fork();
        string fonts = LoadProject(project, "project");
        TestFontFiles.WriteVariable(Path.Combine(fonts, "variable.ttf"), 0x00010000);
        Assert.That(project.Refresh(), Is.True);
        long revision = project.Revision;
        string[] folders = [_installed, Path.Combine(_root, "project")];

        foreach (string folder in folders)
            Directory.Move(folder, folder + " away");
        Assert.Multiple(() =>
        {
            Assert.That(project.Refresh(), Is.False);
            Assert.That(project.IsRegistered(TestFontFiles.Roboto), Is.True);
            Assert.That(project.IsRegistered(TestFontFiles.Variable), Is.True);
        });

        foreach (string folder in folders)
            Directory.Move(folder + " away", folder);
        Assert.That(project.Refresh(), Is.False);
        Assert.That(project.Revision, Is.EqualTo(revision));

        File.Delete(Path.Combine(_installed, "Roboto-Regular.ttf"));
        Assert.That(project.Refresh(), Is.True);
        Assert.That(project.IsRegistered(TestFontFiles.Roboto), Is.False);
    }

    [Test]
    public void AForkHearsOfChangesInTheManagersAboveIt()
    {
        FontManager host = TestFontFiles.CreateManager(_installed);
        FontManager project = host.Fork();
        FontManager scene = project.Fork();
        string fonts = LoadProject(project, "project");
        var revisions = new List<long>();
        void OnChanged(object? sender, EventArgs e) => revisions.Add(scene.Revision);
        long revision = scene.Revision;
        scene.Changed += OnChanged;

        TestFontFiles.WriteVariable(Path.Combine(fonts, "variable.ttf"), 0x00010000);
        scene.Refresh();
        Install("Roboto-Regular.ttf");
        scene.Refresh();
        scene.Refresh();
        Assert.That(revisions, Is.EqualTo(new[] { revision + 1, revision + 2 }));

        scene.Changed -= OnChanged;
        Install("Roboto-Medium.ttf");
        scene.Refresh();
        Assert.That(revisions, Has.Count.EqualTo(2));
    }

    private string Install(string name)
    {
        string path = Path.Combine(_installed, name);
        File.WriteAllBytes(path, TestFontFiles.Read(name));
        return path;
    }

    // Returns the folder for the project's fonts, which is not made.
    private string LoadProject(FontManager fonts, string name)
    {
        string directory = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        fonts.LoadProjectFonts(new Project { Uri = new Uri(Path.Combine(directory, "project.bep")) });
        return Path.Combine(directory, "resources", "fonts");
    }

    private static SKTypeface Resolve(FontManager fonts, FontWeight weight) =>
        fonts.ResolveSkia(new Typeface(TestFontFiles.Roboto, FontStyle.Normal, weight));
}
