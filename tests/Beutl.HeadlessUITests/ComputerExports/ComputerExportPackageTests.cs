using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services.ComputerExports;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests.ComputerExports;

// What another computer is sent for an export.
[TestFixture]
public sealed class ComputerExportPackageTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl-computer-export-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private string Write(string path, string text = "")
    {
        string file = Path.Combine([_folder, .. path.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    // One that has a PostScript name.
    internal static FontFamily WriteFont(string folder)
    {
        Directory.CreateDirectory(folder);
        using Stream input = typeof(ComputerExportPackageTests).Assembly.GetManifestResourceStream("FontWithAxes.ttf")!;
        using Stream output = File.Create(Path.Combine(folder, "axes.ttf"));
        input.CopyTo(output);
        return new FontFamily("Beutl Test Axes");
    }

    private static async Task<ComputerExportPackage> CreateAsync(FontManager fonts, params EngineObject[] objects)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("package", 96, 54, duration: MediaTime.FromSeconds(1));
        for (int i = 0; i < objects.Length; i++)
        {
            EngineObject obj = objects[i];
            await TestShell.AddElementAsync(editor, () => obj, MediaTime.Zero, MediaTime.FromSeconds(1), i);
        }

        var format = new RemoteComputerExportFormat(
            ".mp4", "", new RemoteComputerExportVideo(96, 54, "30/1"), new RemoteComputerExportAudio(44100, 2));
        SceneSnapshot.SceneCapture capture = SceneSnapshot.Capture(scene);
        return await Task.Run(() => ComputerExportPackage.Create(capture, null, format, fonts, "1.0.0")).WaitAsync(TestLimits.Hang);
    }

    private static string GetProject(ComputerExportPackage package) => System.Text.Encoding.UTF8.GetString(package.Project);

    [AvaloniaTest]
    public async Task A_page_comes_with_its_folder()
    {
        string page = Write("page/index.html", "<p>Hello</p><script src=\"node_modules/gsap/gsap.min.js\"></script>");
        Write("page/style.css");
        string logo = Write("page/img/logo 100%.png");
        Write("page/.git/config");
        Write("page/node_modules/react/index.js");
        Write("page/node_modules/gsap/gsap.min.js");
        Write("secret.txt");

        ComputerExportPackage package = await CreateAsync(TestShell.FontManager, new HtmlClip { Source = { Value = HtmlSource.Open(page) } });

        Assert.That(package.Files.Select(file => file.Path),
            Is.EquivalentTo(new[] { "pages/0/index.html", "pages/0/style.css", "pages/0/img/logo 100%.png", "pages/0/node_modules/gsap/gsap.min.js" }),
            "Of the packages only what the page names comes.");
        Assert.That(package.Files.Single(file => file.Path.EndsWith("100%.png", StringComparison.Ordinal)).Source, Is.EqualTo(logo));
        Assert.That(GetProject(package), Does.Contain("\"beutl-media:export/pages/0/index.html\""));
    }

    // The page does not get to it here either.
    [AvaloniaTest]
    [Platform(Exclude = "Win", Reason = "Making a link needs rights there.")]
    public async Task A_link_out_of_the_folder_of_a_page_leads_nowhere()
    {
        string page = Write("page/index.html", "<img src=secret.png><img src=own.png>");
        string own = Write("page/img/own.png");
        File.CreateSymbolicLink(Path.Combine(_folder, "page", "own.png"), own);
        File.CreateSymbolicLink(Path.Combine(_folder, "page", "secret.png"), Write("secret.png"));

        ComputerExportPackage package = await CreateAsync(TestShell.FontManager, new HtmlClip { Source = { Value = HtmlSource.Open(page) } });

        Assert.That(package.Files.Select(file => file.Path), Is.EquivalentTo(new[] { "pages/0/index.html", "pages/0/own.png", "pages/0/img/own.png" }));
    }

    // Such as the folder of a whole project, or the one where everything is downloaded to.
    [AvaloniaTest]
    public async Task Of_a_folder_with_many_files_only_what_the_page_names_comes()
    {
        string page = Write("page/index.html",
            "<link href=\"css/style.css?v=2\"><script src='/app.js'></script><img src=img/%E5%86%99%E7%9C%9F.png><a href=\"../secret.txt\">"
            + "<img srcset=\"img/small 1.png 1x, img/large.png 2x\"><img src=\"img/small 1.png\">");
        Write("page/css/style.css", "body { background: url(../img/back.png) }");
        Write("page/app.js", "fetch(`data/list.json`)");
        Write("page/data/list.json", "[]");
        Write("page/img/back.png");
        Write("page/img/写真.png");
        Write("page/img/small 1.png");
        Write("page/img/large.png");
        Write("secret.txt");
        for (int i = 0; i < 2000; i++) Write($"page/other/{i}.txt");

        ComputerExportPackage package = await CreateAsync(TestShell.FontManager, new HtmlClip { Source = { Value = HtmlSource.Open(page) } });

        Assert.That(package.Files.Select(file => file.Path), Is.EquivalentTo(new[]
        {
            "pages/0/index.html", "pages/0/css/style.css", "pages/0/app.js", "pages/0/data/list.json", "pages/0/img/back.png", "pages/0/img/写真.png",
            "pages/0/img/small 1.png", "pages/0/img/large.png",
        }));
    }

    [AvaloniaTest]
    public async Task A_model_comes_with_its_textures()
    {
        string model = Write("models/triangle.obj", "mtllib surface.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nusemtl surface\nf 1 2 3\n");
        Write("models/surface.mtl", "newmtl surface\nmap_Kd ../textures/red.png\n");
        Directory.CreateDirectory(Path.Combine(_folder, "textures"));
        using (var bitmap = new SkiaSharp.SKBitmap(2, 2))
        using (FileStream stream = File.Create(Path.Combine(_folder, "textures", "red.png")))
            bitmap.Encode(stream, SkiaSharp.SKEncodedImageFormat.Png, 100);
        var source = new ModelSource();
        source.ReadFrom(new Uri(model));
        var world = new Scene3D();
        world.Objects.Add(new Model3D { Source = { Value = source } });

        ComputerExportPackage package = await CreateAsync(TestShell.FontManager, world);

        // The material that was made of the model reads the texture itself too.
        Assert.That(package.Files.Select(file => file.Path), Is.EquivalentTo(new[]
        {
            "models/0/models/triangle.obj", "models/0/models/surface.mtl", "models/0/textures/red.png", "media/3.png",
        }));
        Assert.That(GetProject(package), Does.Contain("\"beutl-media:export/models/0/models/triangle.obj\""));
    }

    // It would be missing there, and the text would look different.
    [AvaloniaTest]
    public async Task A_font_comes_when_only_a_tag_names_it()
    {
        string family = WriteFont(Path.Combine(_folder, "resources", "fonts")).Name;
        FontManager fonts = TestShell.FontManager.Fork();
        fonts.LoadProjectFonts(new Project { Uri = new Uri(Path.Combine(_folder, "project.bep")) });

        ComputerExportPackage with = await CreateAsync(fonts, new TextBlock { Text = { Value = $"<font='{family}'>II</font>" } });
        ComputerExportPackage without = await CreateAsync(fonts, new TextBlock { Text = { Value = "II" } });

        Assert.That(with.Files.Select(file => file.Path), Has.Some.Matches("^resources/fonts/[0-9]+\\.ttf$"));
        Assert.That(with.Files.Select(file => file.Source), Has.Some.StartsWith(_folder));
        Assert.That(without.Files.Select(file => file.Source), Has.None.StartsWith(_folder));
        Assert.That(with.Fonts.Faces.Select(face => face.Family), Has.Some.EqualTo(family));
        Assert.That(without.Fonts.Faces.Select(face => face.Family), Has.None.EqualTo(family));
        Assert.That(with.Fonts.Default, Is.EqualTo(FontFamily.Default.Name));
        Assert.That(with.Fonts.Fallback, Is.EqualTo(fonts.GetFallbackFamilies().Families.Select(family => family.Name)));
    }

    // The default font of the other computer is another one.
    [AvaloniaTest]
    public async Task A_script_that_draws_text_comes_with_the_default_font([Values] bool drawsText)
    {
        FontManager fonts = TestShell.FontManager;
        if (!fonts.GetFontFiles().TryGetValue(FontFamily.Default.Name, out IReadOnlyList<string>? files)) Assert.Ignore("The default font is in no file here.");

        ComputerExportPackage package = await CreateAsync(
            fonts, new CSharpScriptDrawable { Script = { Value = drawsText ? "Canvas.FillText(\"Hello\", 0, 0);" : "Canvas.FillRect(0, 0, 10, 10);" } });

        Assert.That(package.Files.Select(file => file.Source), Is.EquivalentTo(drawsText ? files! : []));
    }

    // The other computer has to know the types that this one knows. What this one cannot read is left out of the video here as well.
    [AvaloniaTest]
    public async Task What_this_computer_cannot_read_either_is_told()
    {
        const string unknown = "[Karaoke]Karaoke:Caption";
        var id = Guid.NewGuid();
        var caption = new JsonObject { ["$type"] = unknown, ["Id"] = id };
        ComputerExportPackage package = await CreateAsync(TestShell.FontManager,
            new TextBlock(), new FallbackDrawable { Json = caption, Reason = FallbackReason.TypeNotFound });

        Assert.That(package.Unreadable, Is.EqualTo(new[] { id }));
        Assert.That(package.Types, Does.Contain(TypeFormat.ToString(typeof(TextBlock))).And.Not.Contain(unknown));
        Assert.That(package.MinAppVersion, Is.EqualTo(FileFormat.Floor), "the project is written in the current format");
        Assert.That(JsonNode.Parse(package.Project)![FileFormat.MinAppVersionKey]!.GetValue<string>(), Is.EqualTo(FileFormat.Floor));
    }

    // An extension can bring nothing else that the scene uses.
    [AvaloniaTest]
    public async Task The_easing_of_a_keyframe_is_among_the_types()
    {
        var shape = new RectShape();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Easing = { Value = new BounceEaseIn() } });
        shape.Width.SetKeyFrameAnimation(animation);

        ComputerExportPackage package = await CreateAsync(TestShell.FontManager, shape);

        Assert.That(package.Types, Does.Contain(TypeFormat.ToString(typeof(BounceEaseIn))));
    }

    // A file that this computer cannot read either is no reason for the other one to refuse the export.
    [AvaloniaTest]
    public async Task What_a_file_is_read_for_is_told_when_it_can_be_read_here()
    {
        TestShell.EnsureDecoder<Beutl.Media.Wave.WaveDecoderInfo>();
        string file = Path.Combine(_folder, "sound.wav");
        ComputerExportHostTests.WriteSound(file);
        var video = new VideoSource();
        video.ReadFrom(new Uri(file));
        var sound = new SoundSource();
        sound.ReadFrom(new Uri(file));

        ComputerExportPackage package = await CreateAsync(TestShell.FontManager,
            new SourceVideo { Source = { Value = video } }, new Beutl.Audio.SourceSound { Source = { Value = sound } });
        Assert.That(package.Files, Is.EqualTo(new[] { new PackedFile("media/0.wav", file, MediaMode.AudioVideo) }), "the file is sent once");

        string folder = Directory.CreateDirectory(Path.Combine(_folder, "packed")).FullName;
        var settings = new ComputerExportSettings(
            "trip.mp4", new RemoteComputerExportFormat(".mp4", ""), null, null, FrameFitMode.Crop, 2, 8_000_000, new LoudnessTarget(-14, -2));
        (RemoteContent content, IReadOnlyList<RemoteContentFile> files) = await package.PackAsync(
            folder, settings, TestShell.Decoders, new ContentHashes(null), CancellationToken.None);

        Assert.That(files[^1].Content, Is.EqualTo(content));
        RemoteComputerExportJob job = JsonSerializer.Deserialize<RemoteComputerExportJob>(File.ReadAllBytes(files[^1].Path), RemoteJson.Options)!;
        Assert.That(job.Files.Select(packed => (packed.Path, packed.Streams)), Is.EqualTo(new[] { ("media/0.wav", "Audio"), ("project.bep", null) }));
        Assert.That(job.Files.Select(packed => packed.Content), Is.EqualTo(files.SkipLast(1).Select(sent => sent.Content)));
        Assert.That((job.FileName, job.FrameFit, job.Supersampling, job.SizeLimit), Is.EqualTo(("trip.mp4", "Crop", 2, (long?)8_000_000)));
        Assert.That(HostedExportSettings.ReadLoudness(job.Loudness, job.PeakLimit), Is.EqualTo(settings.Loudness));
    }
}
