using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Html;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media.Html;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

/// <summary>An HTML composition on the timeline: its clips are elements of their own, beside the ones the scene already has.</summary>
[TestFixture]
[NonParallelizable]
public sealed class HtmlCompositionTimelineTests
{
    private const string Composition = """
        <!doctype html>
        <html>
        <head>
        <style>
          #root { position: relative; width: 640px; height: 480px; background: #101820; }
          .clip { position: absolute; inset: 0; }
          #title { z-index: 3; }
        </style>
        <script>window.__hf = { duration: 10, seek: function (t) { } };</script>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="480">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="scene-2" class="clip" data-start="intro + 0.5" data-duration="3.5" data-track-index="1">Scene 2</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
          <video id="demo" src="media/demo.mp4" data-start="scene-2" data-duration="2" data-has-audio="true"></video>
          <img id="logo" src="media/logo.png" data-start="0" data-duration="2" data-track-index="3">
          <audio id="music" src="media/music.mp3" data-start="0" data-duration="8" data-track-index="4"></audio>
        </div>
        </body>
        </html>
        """;

    private string _folder = null!;
    private string _file = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("html-timeline-").FullName;
        _file = Path.Combine(_folder, "index.html");
        File.WriteAllText(_file, Composition);
    }

    [TearDown]
    public async Task TearDown()
    {
        // The editors go first: what an open editor saves into a folder would be written while the folder is deleted.
        await TestReset.ResetShellAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [AvaloniaTest]
    public async Task A_dropped_composition_puts_its_clips_on_the_timeline_as_elements_and_one_undo_takes_them_back()
    {
        // An image is Beutl's own element only where a browser says where the page puts it, and the headless application has none.
        Directory.CreateDirectory(Path.Combine(_folder, "media"));
        WritePicture(Path.Combine(_folder, "media", "logo.png"));
        IHtmlPageProvider? previous = TestShell.Decoders.HtmlPages;
        TestShell.Decoders.HtmlPages = new InPlaceBrowser();
        using IDisposable restore = System.Reactive.Disposables.Disposable.Create(() =>
            TestShell.Decoders.HtmlPages = previous
        );
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-composition");
        editor.Scene.Duration.Value = MediaTime.FromSeconds(10);
        // The change of the duration is a step of its own, and not part of what is counted below.
        editor.HistoryManager.Commit();
        var importer = editor.GetRequiredService<SceneFileImporter>();
        int undoCount = editor.HistoryManager.UndoCount;

        SceneFileImportResult? result = await importer.AddAsync(editor.Scene, [_file], MediaTime.Zero, 0);
        HeadlessTestHelpers.Settle();

        Element Named(string name) => editor.Scene.Children.Single(e => e.Name.Value == name);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.AddResult.IsSuccess, Is.True, result?.AddResult.Failure?.Message);
            Assert.That(
                editor.Scene.Children.Select(e => e.Name.Value),
                Is.EquivalentTo(new[] { "index", "intro", "scene-2", "title", "demo", "demo (audio)", "logo", "music" })
            );
            Assert.That(
                editor.HistoryManager.UndoCount,
                Is.EqualTo(undoCount + 1),
                "the whole composition is one step"
            );

            // The times are the file's: the composition's time is the scene's, so adding it moves nothing.
            Assert.That(Named("intro").Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(Named("scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)));
            Assert.That(Named("scene-2").Length.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)));
            Assert.That(
                Named("demo").Start.Value,
                Is.EqualTo(MediaTime.FromSeconds(7)),
                "it follows the end of scene-2"
            );
            Assert.That(Named("music").Length.Value, Is.EqualTo(MediaTime.FromSeconds(8)));

            Assert.That(Named("intro").Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.EqualTo("intro"));
            Assert.That(Named("index").Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.Empty);
            Assert.That(Named("demo").Objects.OfType<SourceVideo>(), Is.Not.Empty);
            Assert.That(Named("music").Objects.OfType<SourceSound>(), Is.Not.Empty);
            Assert.That(Named("logo").Objects.OfType<SourceImage>(), Is.Not.Empty);
            Assert.That(
                Named("index").ZIndex.Value,
                Is.LessThan(Named("intro").ZIndex.Value),
                "the page is under its clips"
            );
            Assert.That(
                editor.Scene.Groups.Any(g =>
                    g.Contains(Named("demo").Id.Value) && g.Contains(Named("demo (audio)").Id.Value)
                ),
                Is.True
            );
            Assert.That(editor.Scene.Children.All(e => e.Uri is not null), Is.True);
        }

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(editor.Scene.Children, Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_composition_goes_above_the_elements_the_scene_has_and_leaves_them_alone()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-composition-above");
        editor.Scene.Duration.Value = MediaTime.FromSeconds(10);
        var existing = new Element
        {
            Name = { Value = "mine" },
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = 2 },
        };
        existing.AddObject(new Beutl.Graphics.Shapes.RectShape());
        existing.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "mine.belm"));
        editor.Scene.AddChild(existing, ElementOverlapHandling.Allow, autoAdjustDuration: false);

        var importer = editor.GetRequiredService<SceneFileImporter>();
        await importer.AddAsync(editor.Scene, [_file], MediaTime.FromSeconds(4), 0);
        HeadlessTestHelpers.Settle();

        Element page = editor.Scene.Children.Single(e => e.Name.Value == "index");
        Element intro = editor.Scene.Children.Single(e => e.Name.Value == "intro");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.ZIndex.Value, Is.GreaterThan(existing.ZIndex.Value));
            Assert.That(existing.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(existing.ZIndex.Value, Is.EqualTo(2));
            Assert.That(
                intro.Start.Value,
                Is.EqualTo(MediaTime.Zero),
                "asking for a start of 4 seconds does not move a composition"
            );
        }
    }

    [AvaloniaTest]
    public async Task An_html_page_without_timed_clips_is_one_element_with_the_variables_it_declares()
    {
        string page = Path.Combine(_folder, "card.html");
        File.WriteAllText(
            page,
            "<!doctype html>\n<html data-composition-variables='[{\"id\":\"title\",\"type\":\"string\",\"default\":\"Hello\"}]'>\n<body></body>\n</html>\n"
        );
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-page");
        var importer = editor.GetRequiredService<SceneFileImporter>();

        SceneFileImportResult? result = await importer.AddAsync(editor.Scene, [page], MediaTime.FromSeconds(2), 1);
        HeadlessTestHelpers.Settle();

        Element element = editor.Scene.Children.Single();
        HtmlClip clip = element.Objects.OfType<HtmlClip>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.AddResult.IsSuccess, Is.True, result?.AddResult.Failure?.Message);
            Assert.That(clip.ClipId.Value, Is.Null, "a page is drawn whole, from the start of its element");
            Assert.That(clip.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "title" }));
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        }
    }

    [AvaloniaTest]
    public async Task The_timeline_shows_the_clips_as_elements_in_the_layers_of_their_paint_order()
    {
        // The same composition without the video, whose file this test does not make: the others are there to be drawn.
        string composition = Path.Combine(_folder, "film.html");
        File.WriteAllText(
            composition,
            Composition.Replace(
                "<video id=\"demo\" src=\"media/demo.mp4\" data-start=\"scene-2\" data-duration=\"2\" data-has-audio=\"true\"></video>",
                string.Empty,
                StringComparison.Ordinal
            )
        );
        Directory.CreateDirectory(Path.Combine(_folder, "media"));
        WritePicture(Path.Combine(_folder, "media", "logo.png"));
        WriteSilence(Path.Combine(_folder, "media", "music.wav"), 8 * 44100);
        File.WriteAllText(
            composition,
            File.ReadAllText(composition).Replace("music.mp3", "music.wav", StringComparison.Ordinal)
        );

        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-composition-timeline");
        editor.Scene.Duration.Value = MediaTime.FromSeconds(10);
        // A scene's own element beside them, which is what the composition goes in among.
        var existing = new Element
        {
            Name = { Value = "Caption" },
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 0 },
        };
        existing.AddObject(new Beutl.Graphics.Shapes.RectShape());
        existing.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "caption.belm"));
        editor.Scene.AddChild(existing, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        await editor.GetRequiredService<SceneFileImporter>().AddAsync(editor.Scene, [composition], MediaTime.Zero, 0);
        HeadlessTestHelpers.Settle();

        TimelineTabViewModel model = editor.FindToolTab<TimelineTabViewModel>()!;
        model.Options.Value = model.Options.Value with { Scale = 0.6f, Offset = System.Numerics.Vector2.Zero };
        var view = new TimelineTabView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = 1180,
            Height = 330,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "timeline");

            string?[] shown =
            [
                .. view.GetVisualDescendants()
                    .OfType<ElementView>()
                    .Select(v => (v.DataContext as ElementViewModel)?.Model.Name.Value),
            ];
            Assert.That(shown, Is.SupersetOf(new[] { "film", "intro", "scene-2", "title", "Caption" }));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static void WritePicture(string path)
    {
        using var bitmap = new SKBitmap(InPlaceBrowser.PictureWidth, InPlaceBrowser.PictureHeight);
        bitmap.Erase(new SKColor(0x20, 0x90, 0xd0));
        using SKData data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }

    // A mono 16-bit file of the given number of samples at 44100 hertz, all of them silent.
    private static void WriteSilence(string path, int samples)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        int bytes = samples * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(44100);
        writer.Write(44100 * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        writer.Write(new byte[bytes]);
    }

    // Puts every image where Beutl draws it by itself: at the size of the picture that this test writes, in the middle of the page. What
    // it draws of a page is nothing.
    internal sealed class InPlaceBrowser : IHtmlPageProvider
    {
        public const int PictureWidth = 64;
        public const int PictureHeight = 36;

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) => new Page(request);

        private sealed class Page(HtmlPageRequest request) : IHtmlPage
        {
            public bool HasFrameContract => false;

            public double? Duration => null;

            public Beutl.Media.Bitmap Render(
                double seconds,
                string? variablesJson,
                CancellationToken cancellationToken
            ) =>
                new(
                    (int)(request.Width * request.DeviceScaleFactor),
                    (int)(request.Height * request.DeviceScaleFactor),
                    Beutl.Media.BitmapColorType.Bgra8888,
                    Beutl.Media.BitmapAlphaType.Premul,
                    Beutl.Media.BitmapColorSpace.Srgb
                );

            public IReadOnlyList<HtmlClipMeasure>? MeasureClips(
                double seconds,
                string? variablesJson,
                IReadOnlyList<string> clipIds,
                CancellationToken cancellationToken
            )
            {
                double x = (request.Width - PictureWidth) / 2d,
                    y = (request.Height - PictureHeight) / 2d;
                return
                [
                    .. clipIds.Select(id => new HtmlClipMeasure(
                        id,
                        true,
                        "img",
                        true,
                        [x, y, PictureWidth, PictureHeight],
                        [1, 0, 0, 1, x, y],
                        [0, 0, PictureWidth, PictureHeight],
                        "fill",
                        "50% 50%",
                        1,
                        PictureWidth,
                        PictureHeight,
                        []
                    )),
                ];
            }

            public void Dispose() { }
        }
    }
}
