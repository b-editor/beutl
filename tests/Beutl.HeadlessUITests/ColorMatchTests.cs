using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.ColorGradingTab.ViewModels;
using Beutl.Editor.Components.ColorGradingTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Bitmap = Beutl.Media.Bitmap;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// An element gets the colors of the one before it, from its menu and with clicks on the preview, and the eyedropper of the color
// grading tab. Both pictures have a gray wall with a red and a green box, and the second one is blue and dark.
[TestFixture, NonParallelizable]
public sealed class ColorMatchTests
{
    private static readonly Point s_wall = new(0.5, 0.15);

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_cast_goes_by_itself_and_clicks_on_the_same_thing_give_the_light()
    {
        using Shown shown = await Shown.OpenAsync();
        int steps = shown.History.UndoCount;
        await shown.StartFromMenuAsync();
        shown.Capture("start");
        (Vector3Like left, Vector3Like right) = shown.Walls();
        Assert.Multiple(() =>
        {
            Assert.That(shown.Names, Is.EqualTo(new[] { "基準: 昼", "夕方" }));
            Assert.That(shown.Words, Is.EqualTo("左右で同じ被写体をクリック"));
            Assert.That(right.R / right.B, Is.EqualTo(left.R / left.B).Within(8).Percent, "The cast is gone.");
            Assert.That(right.G, Is.LessThan(left.G * 0.8), "It is still dark.");
        });

        await shown.ClickAsync(0, s_wall);
        Assert.That((shown.Words, shown.Dots(0), shown.Dots(1)), Is.EqualTo(("右側で同じ被写体をクリック", 1, 0)));
        await shown.ClickAsync(1, s_wall);
        shown.Capture("matched");
        (left, right) = shown.Walls();
        Assert.Multiple(() =>
        {
            Assert.That((shown.Words, shown.Dots(0), shown.Dots(1)), Is.EqualTo(("クリックして点を追加", 1, 1)));
            Assert.That(right.R, Is.EqualTo(left.R).Within(5).Percent);
            Assert.That(right.G, Is.EqualTo(left.G).Within(5).Percent);
            Assert.That(right.B, Is.EqualTo(left.B).Within(5).Percent);
        });

        // The last click goes, whether with the button of the bar or the key of the editor.
        HeadlessTestHelpers.Click(shown.Find<Button>("subjectPickUndoButton"), move: true);
        await shown.SettleAsync();
        Assert.That((shown.Words, shown.Walls().Right.G < left.G * 0.8), Is.EqualTo(("左右で同じ被写体をクリック", true)));
        await shown.ClickAsync(1, s_wall);
        Assert.That(shown.Words, Is.EqualTo("左側で同じ被写体をクリック"));
        Assert.That(await shown.Editor.UndoAsync(), Is.True);
        Assert.That((shown.Session is not null, shown.Session!.CanUndo, shown.History.UndoCount), Is.EqualTo((true, false, steps)));

        // Done waits for what the last click changes.
        await shown.ClickAsync(0, s_wall);
        await shown.ClickAsync(1, s_wall, settle: false);
        HeadlessTestHelpers.Click(shown.Find<Button>("subjectPickDoneButton"), move: true);
        await shown.SettleAsync();
        shown.Capture("done");

        var match = (ColorGrading)shown.Effects.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(shown.Session, Is.Null);
            Assert.That(shown.Find<ColorMatchView>("colorMatchView").IsVisible, Is.False);
            Assert.That(match.Exposure.Value, Is.EqualTo(0.69f).Within(0.05));
            Assert.That(match.Gain.Value.R / match.Gain.Value.B, Is.EqualTo(1.75f / 0.62f).Within(8).Percent);
            Assert.That(shown.History.UndoCount, Is.EqualTo(steps + 1));
        });

        // A match that is changed while another one goes on is the user's, so it stays and counts as a part of the picture.
        await shown.StartFromMenuAsync();
        match.Saturation.Value = 10;
        shown.History.Commit("Saturation");
        await shown.SettleAsync();
        HeadlessTestHelpers.Click(shown.Find<Button>("subjectPickDoneButton"), move: true);
        await shown.SettleAsync();
        Assert.That(shown.Effects.Children, Has.Count.EqualTo(2).And.ItemAt(1).SameAs(match));
        GradingColor rest = ((ColorGrading)shown.Effects.Children[0]).Gain.Value;
        Assert.That(rest.R / rest.B, Is.EqualTo(1).Within(0.3), "The cast is gone already.");
        while (shown.Effects.Children.Count > 0) shown.History.Undo();
        Assert.That(shown.History.UndoCount, Is.EqualTo(steps));
    }

    [AvaloniaTest]
    public async Task Another_reference_comes_from_the_timeline_and_leaving_writes_nothing()
    {
        using Shown shown = await Shown.OpenAsync();
        int steps = shown.History.UndoCount;
        await shown.StartFromMenuAsync();
        HeadlessTestHelpers.Click(shown.BorderOf(shown.Other), move: true);
        await shown.SettleAsync();
        Assert.That(shown.Session!.Reference.Element, Is.SameAs(shown.Other));

        shown.Find<Panel>("framePanel").Focus();
        shown.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await shown.SettleAsync();
        Assert.That(shown.Session, Is.Null);

        // So do a lock, and the end of the element.
        await shown.StartFromMenuAsync();
        shown.Target.IsLocked.Value = true;
        await shown.SettleAsync();
        Assert.That(shown.Session, Is.Null);
        shown.Target.IsLocked.Value = false;
        shown.History.Commit("Lock");
        steps = shown.History.UndoCount;
        await shown.StartFromMenuAsync();
        shown.Scene.Children.Remove(shown.Target);
        await shown.SettleAsync();
        Assert.That((shown.Session, shown.Effects.Children.Count), Is.EqualTo(((ColorMatchSession?)null, 0)));
        shown.History.Undo();
        Assert.That(shown.History.UndoCount, Is.EqualTo(steps));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_eyedropper_of_the_color_grading_tab_makes_a_place_gray_with_the_gain_alone()
    {
        using Shown shown = await Shown.OpenAsync();
        var grading = new ColorGrading { Exposure = { Value = 0.5f }, Saturation = { Value = 20 } };
        shown.Effects.Children.Add(grading);
        shown.History.Commit("Grading");
        int steps = shown.History.UndoCount;
        await shown.SettleAsync();
        var tab = new ColorGradingTabViewModel(shown.Editor);
        tab.Effect.Value = grading;
        shown.Editor.OpenToolTab(tab);
        await shown.SettleAsync();

        ToggleButton button = shown.Window.GetVisualDescendants().OfType<ColorGradingTabView>().Single()
            .GetVisualDescendants().OfType<ToggleButton>().Single(control => control.Name == "PickWhiteButton");
        HeadlessTestHelpers.Click(button, move: true);
        await shown.SettleAsync();
        shown.Capture("white-picking");
        Assert.That((tab.IsPickingWhite.Value, shown.Find<SafeLiveRegionTextBlock>("puppetPlacementMessage").Text),
            Is.EqualTo((true, "白またはグレーの部分をクリック。Escで終了")));

        Control image = shown.Window.GetVisualDescendants().OfType<PlayerView>().Single().image;
        shown.Press(image.TranslatePoint(new Point(image.Bounds.Width * s_wall.X, image.Bounds.Height * s_wall.Y), shown.Window)!.Value);
        await tab.PickingWhite.WaitAsync(TestLimits.Hang);
        await shown.SettleAsync();
        shown.Capture("white-picked");

        GradingColor gain = grading.Gain.Value;
        Assert.Multiple(() =>
        {
            Assert.That(tab.IsPickingWhite.Value, Is.False);
            Assert.That(gain.R / gain.G, Is.EqualTo(1 / 0.62f).Within(3).Percent);
            Assert.That(gain.B / gain.G, Is.EqualTo(1 / 1.75f).Within(3).Percent);
            Assert.That((grading.Exposure.Value, grading.Saturation.Value), Is.EqualTo((0.5f, 20f)));
            Assert.That(shown.History.UndoCount, Is.EqualTo(steps + 1));
        });
    }

    private readonly record struct Vector3Like(float R, float G, float B);

    private sealed class Shown : IDisposable
    {
        private readonly DarkBorderTheme _theme = new();

        public required EditViewModel Editor { get; init; }

        public required Window Window { get; init; }

        public Element Target { get; private set; } = null!;

        public Element Other { get; private set; } = null!;

        public Scene Scene => Editor.Scene;

        public HistoryManager History => Editor.HistoryManager;

        public TimelineTabViewModel Timeline => Editor.FindToolTab<TimelineTabViewModel>()!;

        public ColorMatchSession? Session => Editor.Player.ColorMatch.Value;

        public FilterEffectGroup Effects => (FilterEffectGroup)((SourceImage)Target.Objects[0]).FilterEffect.Value!;

        public string? Words => Find<SafeLiveRegionTextBlock>("subjectPickMessage").Text;

        public IEnumerable<string?> Names => Sides.Select(side => side.GetVisualDescendants().OfType<TrimmedTextBlock>().Single().Text);

        private ColorMatchSideView[] Sides => [.. Window.GetVisualDescendants().OfType<ColorMatchSideView>()];

        public static async Task<Shown> OpenAsync()
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("color-match", duration: MediaTime.FromSeconds(12));
            string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
            var window = new Window { Content = new EditView { DataContext = editor }, Width = 1500, Height = 900 };
            window.Show();
            HeadlessTestHelpers.Render(4);
            var shown = new Shown { Editor = editor, Window = window };
            Add("昼", 0, 1, 1, 1);
            shown.Target = Add("夕方", 4, 0.62f, 1, 1.75f, 0.68f);
            shown.Other = Add("夜", 8, 1, 0.9f, 0.7f, 0.5f);
            editor.HistoryManager.Commit("Setup");
            editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(5));
            shown.Timeline.FitAll.Execute();
            await shown.SettleAsync();
            return shown;

            Element Add(string name, double start, float red, float green, float blue, float light = 1)
            {
                string file = Path.Combine(directory, name + ".png");
                WritePicture(file, red * light, green * light, blue * light);
                Element element = ElementDescriptionMaterializer.CreateElement(
                    new SourceImage { Source = { Value = ImageSource.Open(file) }, FrameFit = { Value = FrameFit.Fit } }, name,
                    MediaTime.FromSeconds(start), MediaTime.FromSeconds(3.8), 0, position: null);
                element.Uri = ElementFileNaming.GetUri(scene.Uri!, element.Id.Value);
                scene.Children.Add(element);
                return element;
            }
        }

        public T Find<T>(string name) where T : Control
            => Window.GetVisualDescendants().OfType<PlayerView>().Single().FindControl<T>(name)!;

        public Border BorderOf(Element element) => Window.GetVisualDescendants().OfType<ElementView>()
            .Single(view => (view.DataContext as ElementViewModel)?.Model == element).FindControl<Border>("border")!;

        public async Task StartFromMenuAsync()
        {
            Border border = BorderOf(Target);
            HeadlessTestHelpers.Click(border, null, MouseButton.Right, move: true, ticks: 5);
            var menu = (FAMenuFlyout)border.ContextFlyout!;
            FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.ColorMatchMenu);
            Assert.That(item.IsVisible, Is.True);
            HeadlessTestHelpers.Click(item, move: true);
            await SettleAsync();
            Assert.That(Session, Is.Not.Null);
            Assert.That(Find<Border>("subjectPickBar").IsEffectivelyVisible, Is.True);
        }

        public async Task ClickAsync(int side, Point place, bool settle = true)
        {
            BitmapView picture = Picture(side);
            Press(picture.TranslatePoint(new Point(picture.Bounds.Width * place.X, picture.Bounds.Height * place.Y), Window)!.Value);
            if (settle) await SettleAsync();
        }

        public void Press(Point at)
        {
            Window.MouseMove(at);
            Window.MouseDown(at, MouseButton.Left);
            Window.MouseUp(at, MouseButton.Left);
            HeadlessTestHelpers.Render();
        }

        public int Dots(int side) => Sides[side].GetVisualDescendants().OfType<Canvas>().Single(canvas => canvas.Name == "Dots").Children.Count;

        // The wall as the two pictures show it.
        public (Vector3Like Left, Vector3Like Right) Walls() => (Wall(Session!.Reference), Wall(Session!.Target));

        // Until what was asked for is drawn and shown.
        public async Task SettleAsync()
        {
            HeadlessTestHelpers.Render(2);
            while (Session is { Updating.IsCompleted: false } session)
            {
                await session.Updating.WaitAsync(TestLimits.Hang);
                HeadlessTestHelpers.Render(2);
            }

            HeadlessTestHelpers.Render(4);
        }

        public void Capture(string name) => HeadlessCapture.SaveIfRequested(Window, nameof(ColorMatchTests), name);

        public void Dispose()
        {
            Window.Close();
            _theme.Dispose();
        }

        private static Vector3Like Wall(ColorMatchSide side)
        {
            System.Numerics.Vector3 color = PictureColors.ReadAt(
                side.Picture!.Value, new System.Numerics.Vector2((float)s_wall.X, (float)s_wall.Y))!.Value;
            return new Vector3Like(color.X, color.Y, color.Z);
        }

        private BitmapView Picture(int side) => Sides[side].GetVisualDescendants().OfType<BitmapView>().Single();

        private static void WritePicture(string path, float red, float green, float blue)
        {
            using var bitmap = new Bitmap(320, 180);
            for (int y = 0; y < bitmap.Height; y++)
            {
                Span<Bgra8888> row = bitmap.GetRow<Bgra8888>(y);
                for (int x = 0; x < row.Length; x++)
                {
                    bool isBox = y is >= 80 and < 140;
                    (float r, float g, float b) = isBox && x is >= 40 and < 100 ? (0.3f, 0.06f, 0.05f)
                        : isBox && x is >= 220 and < 280 ? (0.05f, 0.2f, 0.06f)
                        : (0.3f, 0.3f, 0.3f);
                    row[x] = new Bgra8888(Encode(r * red), Encode(g * green), Encode(b * blue), 255);
                }
            }

            bitmap.Save(path, EncodedImageFormat.Png);

            static byte Encode(float linear) => (byte)MathF.Round(255 * Math.Clamp(
                linear <= 0.0031308f ? linear * 12.92f : (1.055f * MathF.Pow(linear, 1 / 2.4f)) - 0.055f, 0, 1));
        }
    }
}
