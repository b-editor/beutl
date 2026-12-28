using System.Runtime.CompilerServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media;

// The host's manager, a fork per open project and a fork per scene editor. Two projects bundle the same
// family/style/weight with different bytes; each is told apart by the fontRevision its head table carries.
public class FontManagerForkTests
{
    private static readonly FontFamily s_family = TestFontFiles.Variable;
    private string _root = null!;

    [SetUp]
    public void CreateRoot() => _root = Directory.CreateTempSubdirectory("beutl-font-fork-").FullName;

    [TearDown]
    public void DeleteRoot() => Directory.Delete(_root, true);

    [Test]
    public void ProjectForksResolveTheSameFamilyFromTheirOwnFonts()
    {
        FontManager host = CreateManager();
        FontManager first = host.Fork();
        FontManager second = host.Fork();
        first.LoadProjectFonts(CreateProject("first", 0x00010000));
        second.LoadProjectFonts(CreateProject("second", 0x00020000));

        Assert.Multiple(() =>
        {
            Assert.That(FontRevision(first), Is.EqualTo(0x00010000));
            Assert.That(FontRevision(second), Is.EqualTo(0x00020000));
            Assert.That(host.IsRegistered(s_family), Is.False, "A fork's fonts must not reach its parent.");
            Assert.That(first.FontFamilies, Does.Contain(s_family));
            Assert.That(host.FontFamilies, Does.Not.Contain(s_family));
            Assert.That(first.GetTypefaces(s_family), Is.Not.Empty);
            Assert.That(host.GetTypefaces(s_family), Is.Empty);
        });
    }

    // Beutl's own face goes before one that is installed, wherever that is, and the project's own font before both.
    [Test]
    public void TheFontsOfAnExportGoBeforeBeutlsOnlyWhenTheyAreOfTheProject()
    {
        FontManager host = CreateManager();
        string own = TestFontFiles.WriteVariable(Path.Combine(_root, "own.ttf"), 0x00010000);
        host.RegisterFont(new Typeface(s_family), () => File.OpenRead(own));
        FontManager project = host.Fork(), export = host.Fork(), installed = host.Fork();

        project.LoadProjectFonts(CreateProject("project", 0x00020000));
        export.LoadExportFonts(CreateProject("export", 0x00020000));
        installed.LoadExportFonts(CreateProject("installed", 0x00020000, "installed"));

        Assert.That(FontRevision(project), Is.EqualTo(0x00020000));
        Assert.That(FontRevision(export), Is.EqualTo(0x00020000));
        Assert.That(FontRevision(installed), Is.EqualTo(0x00010000));
        Assert.That(TestFontFiles.Revision(installed.ResolveSkia(new Typeface(s_family, weight: FontWeight.Black))), Is.EqualTo(0x00020000),
            "a weight that Beutl does not bring");
    }

    // What is regular on one system can be medium on another one, in a family of another name.
    [Test]
    public void TheFontsOfAnExportAreKnownAsOnTheComputerThatAsksForIt([Values] bool inACollection)
    {
        string directory = Path.Combine(_root, "export", "resources", "fonts", "installed");
        Directory.CreateDirectory(directory);
        string[] files = ["Roboto-Regular.ttf", "Roboto-Medium.ttf"];
        if (inACollection) File.WriteAllBytes(Path.Combine(directory, "fonts.ttc"), FontCollectionTests.CreateCollection(files));
        else foreach (string file in files) File.WriteAllBytes(Path.Combine(directory, file), TestFontFiles.Read(file));
        var family = new FontFamily("Beutl Test Roboto");
        FontManager host = CreateManager(), export = host.Fork();

        export.LoadExportFonts(
            new Project { Uri = new Uri(Path.Combine(_root, "export", "project.bep")) },
            new ExportFonts(
                new Dictionary<string, Typeface>
                {
                    ["Roboto-Regular"] = new(family, weight: FontWeight.Light),
                    ["Roboto-Medium"] = new(family, weight: FontWeight.Regular),
                },
                family, [s_family], null));

        Assert.Multiple(() =>
        {
            Assert.That(NameOf(new Typeface(family)), Is.EqualTo("Roboto-Medium"));
            Assert.That(NameOf(new Typeface(family, weight: FontWeight.Light)), Is.EqualTo("Roboto-Regular"));
            Assert.That(export.IsRegistered(TestFontFiles.Roboto), Is.EqualTo(host.IsRegistered(TestFontFiles.Roboto)));
            // A text with a font that is not there, or without one as in a script, is in the default font of that computer.
            Assert.That(NameOf(new Typeface(new FontFamily("Beutl Test Missing"))), Is.EqualTo("Roboto-Medium"));
            Assert.That(MeasureScriptText(""), Is.EqualTo(MeasureScriptText(family.Name)));
            Assert.That(export.GetFallbackFamilies().Families, Is.EqualTo(new[] { s_family }));
            Assert.That(host.GetFallbackFamilies().Families, Is.Empty);
        });

        string? NameOf(Typeface typeface) => export.ResolveSkia(typeface).PostScriptName;

        float MeasureScriptText(string font)
        {
            using var bitmap = new SKBitmap(1, 1);
            using var target = new SKCanvas(bitmap);
            using var canvas = new CSharpScriptCanvas(target, export);
            canvas.SetFont(font, 40);
            return canvas.MeasureText("Beutl 123").Width;
        }
    }

    [Test]
    public void TheFontsAreDescribedAsThisComputerKnowsThem()
    {
        string installed = Path.Combine(_root, "installed");
        Directory.CreateDirectory(installed);
        File.WriteAllBytes(Path.Combine(installed, "fonts.ttc"), FontCollectionTests.CreateCollection("Roboto-Regular.ttf", "Roboto-Medium.ttf"));
        FontManager host = TestFontFiles.CreateManager(installed), project = host.Fork();
        string own = Path.Combine(_root, "project", "resources", "fonts");
        Directory.CreateDirectory(own);
        File.WriteAllBytes(Path.Combine(own, "axes.ttf"), TestFontFiles.Read("BeutlTestAxes.ttf"));
        project.LoadProjectFonts(new Project { Uri = new Uri(Path.Combine(_root, "project", "project.bep")) });
        host.SetFallbackFonts([TestFontFiles.Roboto], s_family);

        ExportFonts fonts = project.DescribeFonts([TestFontFiles.Roboto.Name, "Beutl Test Axes", "Beutl Test Missing"]);

        Assert.Multiple(() =>
        {
            Assert.That(fonts.Faces.Keys, Is.EquivalentTo(new[] { "Roboto-Regular", "Roboto-Medium", "BeutlTestAxes-Regular" }));
            Assert.That(fonts.Faces["Roboto-Medium"], Is.EqualTo(new Typeface(TestFontFiles.Roboto, weight: FontWeight.Medium)));
            Assert.That((fonts.Default, fonts.Emoji), Is.EqualTo((host.DefaultTypeface.FontFamily, s_family)));
            Assert.That(fonts.Fallback, Is.EqualTo(new[] { TestFontFiles.Roboto }));
        });
    }

    [Test]
    public void ASceneForkSeesItsProjectsFontsAndTheInstalledOnes()
    {
        FontManager host = CreateManager();
        FontManager project = host.Fork();
        FontManager scene = project.Fork();
        long sceneRevision = scene.Revision;

        project.LoadProjectFonts(CreateProject("project", 0x00010000));

        Assert.Multiple(() =>
        {
            Assert.That(scene.Revision, Is.Not.EqualTo(sceneRevision), "Loading into a parent changes what its forks resolve.");
            Assert.That(scene.IsRegistered(s_family), Is.True);
            Assert.That(FontRevision(scene), Is.EqualTo(0x00010000));
            Assert.That(scene.ResolveSkia(new Typeface(s_family)), Is.SameAs(project.ResolveSkia(new Typeface(s_family))));
            Assert.That(scene.ResolveSkia(host.DefaultTypeface).FamilyName, Is.EqualTo(host.DefaultTypeface.FontFamily.Name));
        });

        // Fonts loaded into the scene's fork go ahead of the project's, and stay with the scene.
        long projectRevision = project.Revision;
        scene.LoadProjectFonts(CreateProject("scene", 0x00030000));
        Assert.Multiple(() =>
        {
            Assert.That(FontRevision(scene), Is.EqualTo(0x00030000));
            Assert.That(FontRevision(project), Is.EqualTo(0x00010000));
            Assert.That(project.Revision, Is.EqualTo(projectRevision));
        });
    }

    [Test]
    public void InstalledFontsAndTheFallbackOrderAreShared()
    {
        FontManager host = CreateManager();
        FontManager project = host.Fork();
        FontManager sibling = host.Fork();
        project.LoadProjectFonts(CreateProject("project", 0x00010000));
        long siblingRevision = sibling.Revision;

        project.SetFallbackFonts([s_family], null);

        Assert.Multiple(() =>
        {
            Assert.That(host.GetFallbackFamilies().Families, Is.EqualTo(new[] { s_family }));
            Assert.That(sibling.GetFallbackFamilies().Families, Is.EqualTo(new[] { s_family }));
            Assert.That(sibling.Revision, Is.Not.EqualTo(siblingRevision));
        });

        // A sibling's fonts leave the other fork's text alone.
        siblingRevision = sibling.Revision;
        project.LoadProjectFonts(CreateProject("again", 0x00020000));
        Assert.That(sibling.Revision, Is.EqualTo(siblingRevision));
    }

    [Test]
    public void ACapturedForkKeepsItsFontsAfterItsProjectCloses()
    {
        FontManager host = CreateManager();
        string closingDirectory = Path.Combine(_root, "closing");
        // What a background export captured with its scene snapshot.
        FontManager captured = host.Fork();
        captured.LoadProjectFonts(CreateProject("closing", 0x00010000));
        using var resource = CreateText().ToResource(new CompositionContext(MediaTime.Zero) { Fonts = captured });
        resource.Measure(new Size(300, 200));

        // The project closes, its files go, and another project opens.
        host.Fork().LoadProjectFonts(CreateProject("next", 0x00020000));
        Directory.Delete(Path.Combine(closingDirectory, "resources"), true);
        bool changed = false;
        resource.Reconcile(CreateText(), new CompositionContext(MediaTime.Zero) { Fonts = captured }, ref changed);
        resource.Measure(new Size(300, 200));

        Assert.Multiple(() =>
        {
            Assert.That(FontRevision(captured), Is.EqualTo(0x00010000));
            Assert.That(LaidOutFontRevisions(resource), Is.Not.Empty.And.All.EqualTo(0x00010000));
        });
    }

    [Test]
    public async Task InterleavedRendersResolveTheirOwnProjectsFonts()
    {
        FontManager host = CreateManager();
        FontManager[] projects = [host.Fork(), host.Fork()];
        projects[0].LoadProjectFonts(CreateProject("first", 0x00010000));
        projects[1].LoadProjectFonts(CreateProject("second", 0x00020000));
        uint[] expected = [0x00010000, 0x00020000];
        using var stop = new CancellationTokenSource();

        // Editors open and close scenes of both projects while they render.
        Task forking = Task.Run(() =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++)
                _ = projects[i % 2].Fork().IsRegistered(s_family);
        });
        Task<uint[]>[] renders = [.. Enumerable.Range(0, 4).Select(index => Task.Run(() =>
        {
            FontManager scene = projects[index % 2].Fork();
            var revisions = new List<uint>();
            for (int frame = 0; frame < 20; frame++)
            {
                using var resource = CreateText().ToResource(new CompositionContext(MediaTime.Zero) { Fonts = scene });
                resource.Measure(new Size(300, 200));
                revisions.AddRange(LaidOutFontRevisions(resource));
            }
            return revisions.ToArray();
        }))];

        try
        {
            await Task.WhenAll(renders);
        }
        finally
        {
            await stop.CancelAsync();
            await forking;
        }

        for (int index = 0; index < renders.Length; index++)
            Assert.That(renders[index].Result, Is.Not.Empty.And.All.EqualTo(expected[index % 2]));
    }

    [Test]
    public void AForkLetGoReleasesItsFonts()
    {
        FontManager host = CreateManager();
        (WeakReference fork, WeakReference face) = LoadAndDropFork(host);

        for (int i = 0; i < 3 && (fork.IsAlive || face.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Multiple(() =>
        {
            Assert.That(fork.IsAlive, Is.False);
            Assert.That(face.IsAlive, Is.False);
            Assert.That(host.IsRegistered(s_family), Is.False);
        });

        // The same project opened again loads its fonts again.
        FontManager reopened = host.Fork();
        reopened.LoadProjectFonts(new Project { Uri = new Uri(Path.Combine(_root, "closed", "project.bep")) });
        Assert.That(FontRevision(reopened), Is.EqualTo(0x00010000));
    }

    // The HarfBuzz face text shaped with a project's font must go with the fork, as its typeface does.
    [Test]
    public void AForkLetGoReleasesTheFacesItsTextWasShapedWith()
    {
        FontManager host = CreateManager();
        int destroyed = TextShaperFaceCacheTests.DestroyedFaces;
        (WeakReference fork, WeakReference face) = ShapeWithAForkAndDropIt(host);

        for (int i = 0; i < 10 && (fork.IsAlive || face.IsAlive || TextShaperFaceCacheTests.DestroyedFaces == destroyed); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Multiple(() =>
        {
            Assert.That(fork.IsAlive, Is.False);
            Assert.That(face.IsAlive, Is.False, "The shaped text's face must not keep the project's typeface alive.");
            Assert.That(TextShaperFaceCacheTests.DestroyedFaces - destroyed, Is.EqualTo(1),
                "The HarfBuzz face, and the copy of the font data it holds, must be destroyed with the fork.");
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private (WeakReference Fork, WeakReference Face) ShapeWithAForkAndDropIt(FontManager host)
    {
        FontManager fork = host.Fork();
        fork.LoadProjectFonts(CreateProject("closed", 0x00010000));
        using (var text = new FormattedText(fork) { Font = s_family, Size = 32, Text = "IIII" })
            Assert.That(text.Bounds.Width, Is.GreaterThan(0));

        SKTypeface face = fork.ResolveSkia(new Typeface(s_family));
        using (var shaper = new TextShaper(face))
            TextShaperFaceCacheTests.WatchDestruction(shaper.Face);

        return (new WeakReference(fork), new WeakReference(face));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private (WeakReference Fork, WeakReference Face) LoadAndDropFork(FontManager host)
    {
        FontManager fork = host.Fork();
        fork.LoadProjectFonts(CreateProject("closed", 0x00010000));
        Assert.That(fork.TryResolveSkia(new Typeface(s_family), out SKTypeface face), Is.True);
        return (new WeakReference(fork), new WeakReference(face));
    }

    private static TextBlock CreateText()
        => new() { Text = { Value = "IIII" }, FontFamily = { Value = s_family }, Size = { Value = 32 } };

    private static List<uint> LaidOutFontRevisions(TextBlock.Resource resource)
    {
        var revisions = new List<uint>();
        foreach (Span<FormattedText> line in resource.GetTextElements().Lines)
        {
            foreach (FormattedText text in line)
            {
                using SKFont font = text.ToSKFont();
                revisions.Add(TestFontFiles.Revision(font.Typeface));
            }
        }

        return revisions;
    }

    private static uint FontRevision(FontManager fonts) => TestFontFiles.VariableRevision(fonts);

    private Project CreateProject(string name, uint fontRevision, string folder = "")
    {
        string directory = Path.Combine(_root, name);
        TestFontFiles.WriteVariable(Path.Combine(directory, "resources", "fonts", folder, "font.ttf"), fontRevision);
        return new Project { Uri = new Uri(Path.Combine(directory, "project.bep")) };
    }

    private static FontManager CreateManager() => TestFontFiles.CreateManager();
}
