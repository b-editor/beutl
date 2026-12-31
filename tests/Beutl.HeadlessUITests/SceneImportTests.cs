using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SceneImportTests
{
    public enum Blocked { Picture, Sound, Both }

    [AvaloniaTest]
    public async Task File_tab_places_picture_and_sound_together(
        [Values] bool video, [Values] Blocked blocked, [Values(2, 5, 11, 12, 13)] int second)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-import", duration: MediaTime.FromSeconds(16));
        // A cut at the playhead must leave no empty frame, even if the next element is in the way.
        if (second == 11) Block(scene, 0, 0);
        if (blocked != Blocked.Sound) Block(scene, 0, second);
        if (blocked != Blocked.Picture) Block(scene, 1, second);
        int layer = second >= 12 ? 0 : blocked == Blocked.Picture ? 1 : 2;
        await CheckImportAsync(editor, video, layer);
        if (HeadlessCapture.IsRequested && blocked == Blocked.Picture && second == 5)
        {
            var timeline = editor.FindToolTab<TimelineTabViewModel>()!;
            timeline.Options.Value = timeline.Options.Value with { Scale = 0.6f, Offset = System.Numerics.Vector2.Zero };
            var view = new TimelineTabView { DataContext = timeline };
            var window = new Window { Content = view, Width = 1600, Height = 220 };
            window.Show();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(SceneImportTests), video ? "video" : "timeline");
            TimelineTestHost.Close(view, window);
        }
    }

    [AvaloniaTest]
    public async Task Two_files_meet_at_the_cut_even_when_several_layers_are_busy([Values] bool video, [Values] bool blocked)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("two-files", duration: MediaTime.FromSeconds(16));
        if (blocked)
        {
            for (int layer = 0; layer < 3; layer++) Block(scene, layer, 14);
        }
        await CheckImportAsync(editor, video, 0, blocked ? 3 : 0);
    }

    private static async Task CheckImportAsync(EditViewModel editor, bool video, params int[] layers)
    {
        Scene scene = editor.Scene;
        var before = scene.Children.Select(e => (e, e.Range, e.ZIndex.Value)).ToArray();
        MediaTime duration = scene.Duration.Value;
        await ImportAsync(editor, video, withSound: true, layers.Length);
        Element[] added = scene.Children.Except(before.Select(item => item.e)).ToArray();
        Assert.That(added, Has.Length.EqualTo(2 * layers.Length));
        if (!video)
            Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedElements,
                Is.EquivalentTo(added.Where(e => e.Objects.Single() is SceneDrawable)));
        CheckPairs();
        Assert.That(editor.HistoryManager.Undo(), Is.True);
        Assert.That(scene.Children.Select(e => (e, e.Range, e.ZIndex.Value)), Is.EquivalentTo(before));
        Assert.That(scene.Groups, Is.Empty);
        Assert.That(scene.Duration.Value, Is.EqualTo(duration));
        Assert.That(editor.HistoryManager.Redo(), Is.True);
        CheckPairs();

        void CheckPairs()
        {
            Assert.That(scene.Children, Is.EquivalentTo(before.Select(item => item.e).Concat(added)));
            Assert.That(scene.Groups, Has.Count.EqualTo(layers.Length));
            for (int i = 0; i < layers.Length; i++)
            {
                Element picture = added[2 * i];
                Element sound = added[2 * i + 1];
                Assert.That(picture.Objects.Single(), Is.TypeOf(video ? typeof(SourceVideo) : typeof(SceneDrawable)));
                Assert.That(sound.Objects.Single(), Is.TypeOf(video ? typeof(SourceSound) : typeof(SceneSound)));
                Assert.That(scene.Groups.Any(group => group.SetEquals([picture.Id.Value, sound.Id.Value])), Is.True);
                var range = new TimeRange(MediaTime.FromSeconds(2 + 10 * i), MediaTime.FromSeconds(10));
                Assert.That((picture.Range, sound.Range), Is.EqualTo((range, range)));
                Assert.That((picture.ZIndex.Value, sound.ZIndex.Value), Is.EqualTo((layers[i], layers[i] + 1)));
            }
            foreach (var (element, range, row) in before)
            {
                Assert.That((element.Range, element.ZIndex.Value), Is.EqualTo((range, row)));
                Assert.That(added.Any(e => e.ZIndex.Value == row && e.Range.Intersects(range)), Is.False);
            }
        }
    }

    [AvaloniaTest]
    public async Task Silent_file_still_fits_the_gap([Values] bool video)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("silent-file");
        Block(scene, 0, 5);
        await ImportAsync(editor, video, withSound: false, 1);
        Element picture = scene.Children.Single(e => e.Objects.Any(o => o is SceneDrawable or SourceVideo));
        Assert.That(scene.Children, Has.Count.EqualTo(2));
        Assert.That(scene.Groups, Is.Empty);
        Assert.That(picture.ZIndex.Value, Is.Zero);
        Assert.That(picture.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(picture.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
    }

    private static void Block(Scene scene, int layer, int second)
        => scene.Children.Add(new Element
        {
            Name = { Value = "Existing" },
            ZIndex = { Value = layer },
            Start = { Value = MediaTime.FromSeconds(second) },
            Length = { Value = MediaTime.FromSeconds(2) },
        });

    private static async Task ImportAsync(EditViewModel editor, bool video, bool withSound, int count)
    {
        if (video) TestShell.EnsureDecoder<TenSecondDecoder>();
        string root = TestShell.ProjectRoot(editor);
        for (int i = 0; i < count; i++)
        {
            string name = i == 0 ? "Opening" : "Outro";
            if (video)
            {
                File.WriteAllBytes(Path.Combine(root, name + (withSound ? ".paired" : ".silent")), []);
                continue;
            }

            var source = new Scene(320, 240, name)
            {
                Uri = new Uri(Path.Combine(root, name, name + ".scene")),
                Duration = { Value = MediaTime.FromSeconds(10) },
            };
            if (withSound)
                source.Children.Add(new Element { Length = { Value = source.Duration.Value }, Objects = { new SourceSound() } });
            using (TestShell.Editor.SuppressProjectItemActivation())
                editor.Scene.FindHierarchicalParent<Project>()!.Items.Add(source);
        }
        using var browser = new FileBrowserTabViewModel(editor);
        var files = video ? browser.MediaFileItems : browser.SceneItems;
        await HeadlessTestHelpers.WaitUntilAsync(() => files.Count == count);
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(2));
        await browser.AddAsync([.. files], new Border(), new CaptionTemplateChooser());
    }

    private sealed class TenSecondDecoder : IDecoderInfo
    {
        public string Name => "Ten second video";
        public IEnumerable<string> VideoExtensions() => [".paired", ".silent"];
        public IEnumerable<string> AudioExtensions() => [];

        public MediaReader? Open(string file, MediaOptions options)
        {
            string extension = Path.GetExtension(file);
            if (extension is not (".paired" or ".silent")) return null;
            bool video = options.StreamsToLoad.HasFlag(MediaMode.Video);
            bool audio = extension == ".paired" && options.StreamsToLoad.HasFlag(MediaMode.Audio);
            return video || audio ? new Reader(video, audio) : null;
        }
    }

    private sealed class Reader(bool video, bool audio) : MediaReader
    {
        public override VideoStreamInfo VideoInfo => new("test", 300, new PixelSize(80, 80), new Rational(30, 1));
        public override AudioStreamInfo AudioInfo => new("test", new Rational(10, 1), 44100, 2);
        public override bool HasVideo => video;
        public override bool HasAudio => audio;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image) { image = null; return false; }
        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound) { sound = null; return false; }
    }
}
