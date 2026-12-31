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
using Beutl.Testing.Headless;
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
        });

        host.Element.IsLocked.Value = true;
        Assert.That(host.Session.FindPeople(host.Element, MediaTime.Zero), Is.Empty);
        host.Element.IsLocked.Value = false;
        Translate(host.Video).X.Value += 10;
        Assert.That(host.Session.FindPeople(host.Element, MediaTime.Zero), Is.Empty, "What was moved by hand is not replaced.");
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
            try
            {
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return Window.GetVisualDescendants().OfType<FitSubjectButton>().Any(static button => button.IsVisible);
                });
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException(Describe(), ex);
            }

            return Find<FitSubjectButton>();
        }

        private string DescribeModel(FitSubjectViewModel model)
        {
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            object? Get(string name) => typeof(FitSubjectViewModel).GetField(name, Hidden)!.GetValue(model);
            object? Call(string name) => typeof(FitSubjectViewModel).GetMethod(name, Hidden)!.Invoke(model, null);
            string before = $"disposed {((System.Reactive.Disposables.CompositeDisposable)Get("_disposables")!).IsDisposed}, same session {ReferenceEquals(Get("_session"), Session)}, "
                + $"same scene {ReferenceEquals(Get("_scene"), Editor.Scene)}, same picture {ReferenceEquals(Get("_drawable"), Video)}, elements {((Element[])Call("FindElements")!).Length}";
            Call("Update");
            return $"{before}, shown after an update {model.IsShown.Value}";
        }

        // What the button depends on.
        private string Describe()
        {
            string size;
            try
            {
                size = $"{FramedMedia.Find(Editor.Scene, Element)?.ReadSize(_app.Decoders)}";
            }
            catch (Exception ex)
            {
                size = ex.ToString();
            }

            FitSubjectButton[] buttons = [.. Window.GetVisualDescendants().OfType<FitSubjectButton>()];
            return $"""
                buttons: {string.Join(", ", buttons.Select(button => $"visible {button.IsVisible}, shown {(button.DataContext as FitSubjectViewModel)?.IsShown.Value}"))}
                people: {_app.People?.IsAvailable}, fits: {Session.CanFit(Element)}, size: {size}
                first picture: {ReferenceEquals(FramedMedia.Find(Editor.Scene, Element)?.Drawable, Video)}, frame: {Editor.Scene.FrameSize.Value}, fit: {Video.FrameFit.Value}
                {string.Join(", ", buttons.Select(button => button.DataContext).OfType<FitSubjectViewModel>().Select(DescribeModel))}
                selected: {Editor.GetRequiredService<IEditorSelection>().SelectedElements.Count}, tabs: {string.Join(", ", Window.GetVisualDescendants().OfType<UserControl>().Select(static view => view.GetType().Name).Distinct())}
                """;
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
