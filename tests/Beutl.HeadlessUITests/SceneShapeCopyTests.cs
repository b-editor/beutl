using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Controls;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.SubjectFraming;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Core.RuntimeComponents;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using AvaPoint = Avalonia.Point;
using Matrix = Beutl.Graphics.Matrix;
using PixelSize = Beutl.Media.PixelSize;

namespace Beutl.HeadlessUITests;

// A copy of a scene in a frame of another shape, whose video follows the people in it.
[TestFixture]
public sealed class SceneShapeCopyTests
{
    // The person who takes the most of the picture stands at the left, and another one at the right.
    private static readonly PersonBox s_large = new(0.1f, 0.1f, 0.3f, 0.9f, 0.9f);
    private static readonly PersonBox s_small = new(0.7f, 0.4f, 0.1f, 0.5f, 0.8f);
    // So near to the first one that a square frame shows both.
    private static readonly PersonBox s_near = new(0.42f, 0.3f, 0.1f, 0.6f, 0.8f);

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_menu_of_the_scene_opens_an_upright_copy_that_follows_the_person()
    {
        using Host host = await Host.CreateAsync("shape-copy", [s_large, s_small]);
        ScenePanelView panel = host.Find<ScenePanelView>();

        panel.FindControl<Button>("copyButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        FAMenuFlyoutItem[] items = [.. panel.CopyMenu!.Items.OfType<FAMenuFlyoutItem>()];
        Assert.That(items.Select(item => (item.Text, ItemDetail.GetText(item))), Is.EqualTo(new[]
        {
            ("9:16", "1080 × 1920"), ("1:1", "1080 × 1080"), ("4:5", "1080 × 1350"), ("21:9", "2560 × 1080"),
        }));
        HeadlessCapture.SaveIfRequested(host.Window, "SceneShapeCopy", "menu");
        items[0].RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        panel.CopyMenu.Hide();
        EditViewModel copy = await host.WaitForCopyAsync();

        SourceVideo original = host.Video;
        host.Show(copy);
        await host.Session.Running;
        SourceVideo video = host.Video;
        TranslateTransform translate = Translate(video);
        Assert.Multiple(() =>
        {
            Assert.That(Path.GetFileName(copy.Scene.Uri!.LocalPath), Is.EqualTo(Path.GetFileNameWithoutExtension(host.Source.Uri!.LocalPath) + " 9x16.scene"));
            Assert.That(copy.Scene.FrameSize.Value, Is.EqualTo(new PixelSize(1080, 1920)));
            Assert.That(copy.Scene.Children.Select(element => element.Id.Value), Is.Not.AnyOf([.. host.Source.Children.Select(element => element.Id.Value)]));
            Assert.That(video.FrameFit.Value, Is.EqualTo(FrameFit.Fill));
            Assert.That(translate.X.Value, Is.EqualTo((0.5f - s_large.CenterX) * 1920 * (1920 / 1080f)).Within(1));
            Assert.That(copy.HistoryManager.CanUndo, Is.True);
            // The first scene is as it was.
            Assert.That(host.Source.FrameSize.Value, Is.EqualTo(new PixelSize(1920, 1080)));
            Assert.That(original.FrameFit.Value, Is.EqualTo(FrameFit.Fit));
            Assert.That(Translate(original).X.Value, Is.Zero);
        });

        copy.HistoryManager.Undo();
        Assert.That(translate.X.Value, Is.Zero, "in the middle, as it was opened");
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task Another_person_is_picked_in_the_whole_picture()
    {
        using Host host = await Host.CreateAsync("shape-pick", [s_large, s_small], upright: true);
        FitSubjectButton button = await host.WaitForButtonAsync();
        host.Choose(button, FramingWay.WhenNeeded);
        await host.Session.Running;

        host.Choose(button, "PickPerson");
        HeadlessTestHelpers.Render(3);
        PlayerView player = host.Find<PlayerView>();
        Assert.That(host.Editor.Player.FrameMatrix.Value.M11, Is.LessThan(1), "small enough for all of the picture");
        PickablePerson other = host.Session.FindPeople(host.Element, MediaTime.Zero).Single();
        AvaPoint at = host.ToWindow(other);
        host.Window.MouseMove(at);
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(host.Window, "SceneShapeCopy", "pick");
        Assert.That(player.FindControl<SceneInputPickOverlay>("personPickOverlay")!.IsBoxShown, Is.True);
        host.Window.MouseDown(at, MouseButton.Left);
        host.Window.MouseUp(at, MouseButton.Left);
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(host.Editor.Player.FrameMatrix.Value, Is.EqualTo(Matrix.Identity), "as it was");
            Assert.That(Translate(host.Video).X.Value, Is.EqualTo((0.5f - s_small.CenterX) * 1920 * (1920 / 1080f)).Within(1));
            Assert.That(host.Editor.GetRequiredService<IEditorSelection>().SelectedElements, Is.EqualTo(new[] { host.Element }));
            Assert.That(host.Session.FindPeople(host.Element, MediaTime.Zero), Has.Count.EqualTo(1));
            Assert.That(host.Session.FindPeople(host.Element, host.Element.Range.End), Is.Empty, "The frame does not show the picture any more.");
        });

        host.Element.IsLocked.Value = true;
        Assert.That(host.Session.FindPeople(host.Element, MediaTime.Zero), Is.Empty);
        host.Element.IsLocked.Value = false;
        Translate(host.Video).X.Value += 10;
        Assert.That(host.Session.FindPeople(host.Element, MediaTime.Zero), Is.Empty, "What was moved by hand is not replaced.");
    }

    [AvaloniaTest]
    public async Task The_frame_only_view_ends_the_choice_and_brings_back_the_zoom_from_before_it()
    {
        using Host host = await Host.CreateAsync("shape-frame-only", [s_large, s_small], upright: true);
        FitSubjectButton button = await host.WaitForButtonAsync();
        host.Choose(button, FramingWay.WhenNeeded);
        await host.Session.Running;
        Matrix zoomed = Matrix.CreateScale(2, 2) * Matrix.CreateTranslation(30, 20);
        host.Editor.Player.FrameMatrix.Value = zoomed;
        host.Choose(button, "PickPerson");
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Editor.Player.FrameMatrix.Value.M11, Is.LessThan(1), "small enough for all of the picture");

        host.Editor.Player.SetFrameOnlyView(true);
        HeadlessTestHelpers.Render(3);
        Assert.That((host.Session.Picking.Value, host.Editor.Player.FrameMatrix.Value), Is.EqualTo(((Element?)null, Matrix.Identity)));
        host.Editor.Player.SetFrameOnlyView(false);
        HeadlessTestHelpers.Render(3);

        Assert.That(host.Editor.Player.FrameMatrix.Value, Is.EqualTo(zoomed));
    }

    [AvaloniaTest]
    public async Task A_picture_that_is_moved_during_the_download_stays_there()
    {
        using Host host = await Host.CreateAsync("shape-download", [s_large], upright: true);
        string home = Directory.CreateTempSubdirectory("beutl-people-").FullName;
        try
        {
            // ONNX Runtime is there, and the models are not.
            using var components = new RuntimeComponentManager(home, static () => new FakeServer(_ => throw new AssertionException("Nothing is to be downloaded.")));
            var runtime = new OnnxRuntimeComponent(home, new OnnxRuntimeDistribution("1", "test", []));
            string library = Directory.CreateDirectory(Path.Combine(HomeLayout.GetPath(home, HomeLayout.OnnxRuntime), "1-test")).FullName;
            File.WriteAllText(Path.Combine(library, OnnxRuntimeLibrary.LibraryName), "");
            File.WriteAllText(Path.Combine(library, OnnxRuntimeComponent.MarkerName), "{}");
            components.Register(runtime);
            var downloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var model = new FakeComponent(Path.Combine(home, "models")) { Installing = (_, token) => downloaded.Task.WaitAsync(token) };
            var installation = ModelInstallation.Create(components, model, modelSize: 1, () => model.IsInstalled ? model.Directory : null);
            using var people = new PeopleFinder(static () => TestShell.Decoders, installation, static () => new Detector([s_large]));
            using var session = new SubjectFramingSession(host.Editor, people);

            session.Start([host.Element], FramingWay.WhenNeeded);
            Assert.That(session.Status.Value?.State, Is.EqualTo(FramingState.Downloading));
            Translate(host.Video).X.Value = 123;
            downloaded.SetResult();
            await session.Running;

            Assert.Multiple(() =>
            {
                Assert.That(Translate(host.Video).X.Value, Is.EqualTo(123));
                Assert.That(session.Status.Value, Is.Null);
            });
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_click_on_somebody_else_in_the_frame_follows_them()
    {
        using Host host = await Host.CreateAsync("shape-click", [s_large, s_near], upright: true);
        host.Editor.Scene.FrameSize.Value = new PixelSize(1080, 1080);
        host.Choose(await host.WaitForButtonAsync(), FramingWay.WhenNeeded);
        await host.Session.Running;
        HeadlessTestHelpers.Render(3);

        AvaPoint at = host.ToWindow(host.Session.FindPeople(host.Element, MediaTime.Zero).Single());
        host.Window.MouseMove(at);
        host.Window.MouseDown(at, MouseButton.Left);
        host.Window.MouseUp(at, MouseButton.Left);

        Assert.That(Translate(host.Video).X.Value, Is.EqualTo((0.5f - s_near.CenterX) * 1920).Within(1));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_picture_without_anybody_stays_and_the_preview_says_so()
    {
        using Host host = await Host.CreateAsync("shape-nobody", [], upright: true);
        FitSubjectButton button = await host.WaitForButtonAsync();
        host.Choose(button, FramingWay.WhenNeeded);
        await host.Session.Running;
        HeadlessTestHelpers.Render(3);

        PlayerView player = host.Find<PlayerView>();
        Assert.Multiple(() =>
        {
            Assert.That(player.FindControl<Border>("framingTag")!.IsVisible, Is.True);
            Assert.That(player.FindControl<Avalonia.Controls.TextBlock>("framingText")!.Text, Is.EqualTo("被写体が見つかりません"));
            Assert.That(Translate(host.Video).X.Value, Is.Zero);
            Assert.That(host.Editor.HistoryManager.CanUndo, Is.False);
        });

        host.Editor.Scene.FrameSize.Value = new PixelSize(1280, 720);
        HeadlessTestHelpers.Render(3);
        Assert.That(button.IsVisible, Is.False, "The frame shows all of the picture.");
    }

    private static TranslateTransform Translate(Drawable drawable)
        => CanonicalTransformLayout.FindCanonicalTransforms(drawable.Transform.Value).Translate!;

    private sealed class Host : IDisposable
    {
        private static bool s_isRegistered;
        private readonly TestApp _app = (TestApp)Application.Current!;
        private readonly DarkBorderTheme _theme = new();

        public required EditViewModel Editor { get; set; }

        public required Scene Source { get; init; }

        public Window Window { get; } = new() { Width = 1280, Height = 800 };

        public Element Element => Editor.Scene.Children.Single();

        public SourceVideo Video => (SourceVideo)Element.Objects[0];

        public SubjectFramingSession Session => Editor.GetRequiredService<SubjectFramingSession>();

        public static async Task<Host> CreateAsync(string name, PersonBox[] people, bool upright = false)
        {
            (_, Scene scene, EditViewModel editor) = upright
                ? await TestShell.OpenNewSceneAsync(name, 1080, 1920, duration: MediaTime.FromSeconds(2))
                : await TestShell.OpenNewSceneAsync(name, 1920, 1080, duration: MediaTime.FromSeconds(2));
            var host = new Host { Editor = editor, Source = scene };
            if (!s_isRegistered) host._app.Decoders.Register(new Decoder());
            s_isRegistered = true;
            host._app.People = PeopleFinder.Create(() => host._app.Decoders, () => new Detector(people));
            string file = Path.Combine(TestShell.ProjectRoot(editor), "people.framingtest");
            File.WriteAllText(file, name);
            var source = new VideoSource();
            source.ReadFrom(new Uri(file));
            await TestShell.AddElementAsync(
                editor, () => new SourceVideo { Source = { Value = source }, FrameFit = { Value = FrameFit.Fit } }, MediaTime.Zero, MediaTime.FromSeconds(2));
            editor.HistoryManager.Clear();
            editor.GetRequiredService<IEditorSelection>().Select(upright ? scene.Children[0] : null);
            host.Show(editor);
            host.Window.Show();
            HeadlessTestHelpers.Render(3);
            return host;
        }

        public void Show(EditViewModel editor)
        {
            Editor = editor;
            Window.Content = new EditView { DataContext = editor };
            HeadlessTestHelpers.Render(3);
        }

        public T Find<T>()
            where T : Control
            => Window.GetVisualDescendants().OfType<T>().Single();

        public async Task<EditViewModel> WaitForCopyAsync()
        {
            EditViewModel? copy = null;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                copy = TestShell.Editor.SelectedTabItem.Value?.Context.Value as EditViewModel;
                return copy is not null && copy.Scene != Source;
            });
            return copy!;
        }

        public async Task<FitSubjectButton> WaitForButtonAsync()
        {
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return Window.GetVisualDescendants().OfType<FitSubjectButton>().Any(static button => button.IsVisible);
            });
            return Find<FitSubjectButton>();
        }

        public void Choose(FitSubjectButton button, object tag)
        {
            button.Open();
            button.Menu!.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Tag, tag)).RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            button.Menu.Hide();
        }

        public AvaPoint ToWindow(PickablePerson person)
        {
            PlayerView player = Find<PlayerView>();
            Matrix toFrame = person.Placement;
            Beutl.Graphics.Point center = toFrame.Transform(new Beutl.Graphics.Point(person.Box.CenterX, person.Box.CenterY));
            Control image = player.image;
            double scale = image.Bounds.Width / Editor.Scene.FrameSize.Value.Width;
            return image.TranslatePoint(new AvaPoint(center.X * scale, center.Y * scale), Window)!.Value;
        }

        public void Dispose()
        {
            Window.Close();
            HeadlessTestHelpers.Settle();
            _app.People = null;
            _theme.Dispose();
        }
    }

    private sealed class Detector(PersonBox[] people) : IPersonDetector
    {
        public PeopleInPicture Find(SKBitmap picture) => new(people, []);

        public void Dispose()
        {
        }
    }

    private sealed class Decoder : IDecoderInfo
    {
        public string Name => "Framing test";

        public MediaReader? Open(string file, MediaOptions options) => Path.GetExtension(file) == ".framingtest" ? new Reader() : null;

        public IEnumerable<string> VideoExtensions() => [".framingtest"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    // Two seconds of one gray, with a lighter part at the right.
    private sealed class Reader : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } = new("test", 60, new PixelSize(320, 180), new Rational(30, 1));

        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Beutl.Media.Bitmap>? image)
        {
            image = null;
            if (frame is < 0 or >= 60) return false;

            var bitmap = new Beutl.Media.Bitmap(320, 180);
            Span<Bgra8888> pixels = bitmap.GetPixelSpan<Bgra8888>();
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = i % 320 < 200 ? new Bgra8888(90, 90, 90, 255) : new Bgra8888(170, 170, 170, 255);
            image = Ref<Beutl.Media.Bitmap>.Create(bitmap);
            return true;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }
}
