using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Controls;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using Rect = Avalonia.Rect;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

// What an element on the timeline shows of itself: its name, which stays in view and is a tag over pictures and waveforms, and
// whether anything of it is rendered.
[TestFixture]
public sealed class ElementNameTests
{
    // "film", "sound" and "box" on the first three rows, from 1 to 9 seconds. The film and the sound have no file, so they show
    // the ground that their pictures and their waveform would be on.
    private static async Task<TimelineTestHost> CreateAsync(double scale = 1)
    {
        ElementDescription Clip(int row, Func<EngineObject> create)
            => new(MediaTime.FromSeconds(1), MediaTime.FromSeconds(8), row, new ElementSource.EngineObject(create));

        TimelineTestHost host = await TimelineTestHost.CreateAsync("element-names", MediaTime.FromSeconds(20),
            [Clip(0, () => new SourceVideo()), Clip(1, () => new SourceSound()), Clip(2, () => new RectShape())],
            theme: ThemeVariant.Dark);
        foreach (Element element in host.Scene.Children)
            element.Name.Value = element.ZIndex.Value switch { 0 => "film", 1 => "sound", _ => "box" };
        host.Model.ClearSelected();
        host.Model.Options.Value = host.Model.Options.Value with { Scale = (float)scale };
        HeadlessTestHelpers.Render(4);
        return host;
    }

    private static Element Find(TimelineTestHost host, string name) => host.Scene.Children.Single(element => element.Name.Value == name);

    private static ElementView View(TimelineTestHost host, string name) => host.View.GetVisualDescendants().OfType<ElementView>()
        .Single(view => (view.DataContext as ElementViewModel)?.Model.Name.Value == name);

    private static ElementNameHost Host(TimelineTestHost host, string name) => View(host, name).FindControl<ElementNameHost>("nameHost")!;

    private static double Veil(TimelineTestHost host, string name) => View(host, name).FindControl<Border>("veil")!.Opacity;

    // Where the text of the name starts, from the left edge of the view.
    private static double TextLeft(TimelineTestHost host, string name)
        => View(host, name).FindControl<TextBlock>("textBlock")!.TranslatePoint(default, host.Content)!.Value.X;

    private static void ScrollTo(TimelineTestHost host, float x)
    {
        host.Model.Options.Value = host.Model.Options.Value with { Offset = new System.Numerics.Vector2(x, 0) };
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Content.Offset.X, Is.EqualTo(x).Within(0.01));
    }

    private static ILayerAttributeService Layers(TimelineTestHost host)
        => host.Model.EditorContext.GetRequiredService<ILayerAttributeService>();

    [AvaloniaTest]
    [TestCase("film")]
    [TestCase("box")]
    public async Task The_name_stays_at_the_edge_of_the_view_while_its_element_begins_before_it(string name)
    {
        using TimelineTestHost host = await CreateAsync();
        // The element is from 150 to 1350 px, with a border and the room before the name.
        Assert.That(TextLeft(host, name), Is.EqualTo(157).Within(0.01));

        ScrollTo(host, 100);
        Assert.That(TextLeft(host, name), Is.EqualTo(57).Within(0.01), "The start is still in view.");
        ScrollTo(host, 600);
        Assert.That(TextLeft(host, name), Is.EqualTo(6).Within(0.01));
        ScrollTo(host, 600.4f);
        Assert.That(TextLeft(host, name), Is.EqualTo(6).Within(0.01), "It stays on its pixel.");

        // The element takes the name along where only its end is left in view.
        ScrollTo(host, 1335);
        ElementView view = View(host, name);
        TextBlock text = view.FindControl<TextBlock>("textBlock")!;
        double end = view.border.TranslatePoint(new AvaPoint(view.border.Bounds.Width, 0), host.Content)!.Value.X;
        Assert.That(TextLeft(host, name) + text.Bounds.Width, Is.LessThan(end));
        Assert.That(TextLeft(host, name), Is.LessThan(6));

        ScrollTo(host, 0);
        Assert.That(TextLeft(host, name), Is.EqualTo(157).Within(0.01));
    }

    [AvaloniaTest]
    public async Task Over_pictures_and_waveforms_the_name_is_a_tag_on_a_dark_ground()
    {
        using TimelineTestHost host = await CreateAsync();
        Color color = ((ElementViewModel)View(host, "sound").DataContext!).Color.Value;
        var waveform = View(host, "sound").FindControl<WaveformControl>("waveformControl")!;

        Assert.Multiple(() =>
        {
            foreach (string name in new[] { "film", "sound" })
            {
                Rect tag = Host(host, name).TagBounds;
                Assert.That(tag.TopLeft, Is.EqualTo(default(AvaPoint)), name);
                Assert.That(tag.Height, Is.EqualTo(ElementNameHost.TagHeight), name);
                Assert.That(tag.Width, Is.EqualTo(View(host, name).FindControl<TextBlock>("textBlock")!.Bounds.Width + 14).Within(1), name);
            }

            Assert.That(Host(host, "box").TagBounds, Is.EqualTo(default(Rect)));
            Assert.That(((ISolidColorBrush)Host(host, "sound").TagBrush!).Color, Is.EqualTo(color));
            Assert.That(((ISolidColorBrush)waveform.WaveformBrush!).Color, Is.EqualTo(color));
            Assert.That(((ISolidColorBrush)View(host, "box").border.Background!).Color,
                Is.EqualTo(((ElementViewModel)View(host, "box").DataContext!).Color.Value));
            Assert.That(GetBrightness(Pixel(host, "sound", 400)), Is.LessThan(0.35 * GetBrightness((color.R, color.G, color.B))));
            Assert.That(Pixel(host, "sound", 4), Is.EqualTo(((int)color.R, (int)color.G, (int)color.B)), "The tag has the color itself.");
        });

        host.Window.RequestedThemeVariant = ThemeVariant.Light;
        HeadlessTestHelpers.Render(2);
        Assert.That(GetBrightness(ToTuple(((ISolidColorBrush)waveform.WaveformBrush!).Color)), Is.LessThan(0.7 * GetBrightness(ToTuple(color))));

        static (int, int, int) ToTuple(Color c) => (c.R, c.G, c.B);
    }

    [AvaloniaTest]
    public async Task A_long_name_leaves_most_of_the_element_until_the_pointer_is_on_it()
    {
        using TimelineTestHost host = await CreateAsync();
        Element film = Find(host, "film");
        film.Name.Value = "The film of the harbor in the evening, third take";
        HeadlessTestHelpers.Render(3);
        ElementNameHost name = Host(host, film.Name.Value);
        double cut = name.TagBounds.Width;
        Assert.That(cut, Is.InRange(180, 200));

        host.Window.MouseMove(name.TranslatePoint(new AvaPoint(60, 10), host.Window)!.Value);
        HeadlessTestHelpers.Render(3);
        Assert.That(name.TagBounds.Width, Is.GreaterThan(250), "The whole name.");
        Assert.That(host.Window.InputHitTest(name.TranslatePoint(new AvaPoint(60, 10), host.Window)!.Value), Is.Not.SameAs(name),
            "The tag leaves the pointer to the element.");

        host.Window.MouseMove(name.TranslatePoint(new AvaPoint(600, 10), host.Window)!.Value);
        HeadlessTestHelpers.Render(3);
        Assert.That(name.TagBounds.Width, Is.EqualTo(cut));

        // 8 seconds are 72 px, and then 48 px.
        host.Model.Options.Value = host.Model.Options.Value with { Scale = 0.06f };
        HeadlessTestHelpers.Render(4);
        name = Host(host, film.Name.Value);
        Assert.That(name.TagBounds.Width, Is.InRange(30, 70 * 0.62));
        host.Model.Options.Value = host.Model.Options.Value with { Scale = 0.04f };
        HeadlessTestHelpers.Render(4);
        name = Host(host, film.Name.Value);
        Assert.That(name.TagBounds.Width, Is.Zero, "There is only room for an ellipsis.");
        Assert.That(((ISolidColorBrush)View(host, film.Name.Value).border.BorderBrush!).Color,
            Is.EqualTo(((ElementViewModel)View(host, film.Name.Value).DataContext!).Color.Value), "The border has the color in its place.");
    }

    [AvaloniaTest]
    [TestCase("film")]
    [TestCase("box")]
    public async Task A_name_is_typed_over_the_rest_of_the_element_in_view(string name)
    {
        using TimelineTestHost host = await CreateAsync();
        ScrollTo(host, 600);
        ElementView view = View(host, name);
        ((ElementViewModel)view.DataContext!).RenameRequested();
        HeadlessTestHelpers.Render(3);

        TextBox box = view.FindControl<TextBox>("textBox")!;
        Assert.Multiple(() =>
        {
            Assert.That(box.IsFocused, Is.True);
            Assert.That(box.TranslatePoint(default, host.Content)!.Value.X, Is.EqualTo(0).Within(0.01));
            // The element ends at 1350 px.
            Assert.That(box.Bounds.Width, Is.EqualTo(749).Within(0.01));
        });
    }

    [AvaloniaTest]
    public async Task An_element_dims_while_its_layer_keeps_all_of_it_out()
    {
        using TimelineTestHost host = await CreateAsync();
        ILayerAttributeService layers = Layers(host);
        await CheckAsync(film: false, sound: false, box: false);

        layers.SetVideoMuted(host.Scene, 0, true);
        layers.SetVideoMuted(host.Scene, 1, true);
        await CheckAsync(film: true, sound: false, box: false);
        layers.SetAudioMuted(host.Scene, 1, true);
        await CheckAsync(film: true, sound: true, box: false);
        layers.SetVideoMuted(host.Scene, 0, false);
        layers.SetVideoMuted(host.Scene, 1, false);
        layers.SetAudioMuted(host.Scene, 1, false);
        layers.SetSolo(host.Scene, 1, true);
        await CheckAsync(film: true, sound: false, box: true);
        layers.SetSolo(host.Scene, 1, false);
        await CheckAsync(film: false, sound: false, box: false);

        async Task CheckAsync(bool film, bool sound, bool box)
        {
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return IsDimmed("film") == film && IsDimmed("sound") == sound && IsDimmed("box") == box;
            }, TestLimits.Hang, $"film {Veil(host, "film")}, sound {Veil(host, "sound")}, box {Veil(host, "box")}");
        }

        bool? IsDimmed(string name) => Veil(host, name) switch { 0 => false, > 0.619 => true, _ => null };
    }

    // Too narrow for a view of its own, an element is painted with the others.
    [AvaloniaTest]
    public async Task A_narrow_element_has_the_ground_of_its_pictures_and_dims_too()
    {
        // 8 seconds are 24 px.
        using TimelineTestHost host = await CreateAsync(scale: 0.02);
        Assert.That(host.View.GetVisualDescendants().OfType<ElementView>(), Is.Empty);
        Color filmColor = Find(host, "film").AccentColor.Value.ToAvaColor();
        Color boxColor = Find(host, "box").AccentColor.Value.ToAvaColor();
        (int, int, int) film = Middle(0);
        (int, int, int) box = Middle(2);
        Assert.Multiple(() =>
        {
            Assert.That(GetBrightness(film), Is.InRange(1, 0.4 * GetBrightness((filmColor.R, filmColor.G, filmColor.B))));
            Assert.That(box, Is.EqualTo(((int)boxColor.R, (int)boxColor.G, (int)boxColor.B)));
        });

        Layers(host).SetVideoMuted(host.Scene, 2, true);
        HeadlessTestHelpers.Render(3);
        Assert.That(GetBrightness(Middle(2)), Is.LessThan(0.5 * GetBrightness(box)));
        Layers(host).SetVideoMuted(host.Scene, 2, false);
        HeadlessTestHelpers.Render(3);
        Assert.That(Middle(2), Is.EqualTo(box));

        host.Model.SelectElement(host.Model.GetViewModelFor(Find(host, "box"))!);
        HeadlessTestHelpers.Render(3);
        Assert.That(GetBrightness(At(51)), Is.GreaterThan(600), "The outline of a selected one is light on the dark theme.");
        Assert.That(At(52), Is.EqualTo(box), "It is 1 px wide.");
        host.Model.ClearSelected();
        HeadlessTestHelpers.Render(3);

        // The one under the pointer gets a view, which looks the same.
        host.Window.MouseMove(host.Content.TranslatePoint(new AvaPoint(15, 12), host.Window)!.Value);
        HeadlessTestHelpers.Render(3);
        Assert.That(View(host, "film").border.Bounds.Width, Is.EqualTo(24).Within(1));
        Assert.That(GetBrightness(Middle(0)), Is.EqualTo(GetBrightness(film)).Within(3));
        host.Window.MouseMove(host.Content.TranslatePoint(new AvaPoint(500, 200), host.Window)!.Value);
        HeadlessTestHelpers.Render(3);
        Assert.That(Middle(0), Is.EqualTo(film));

        // The film now lies on the box, which it hides.
        host.Scene.Children.Move(2, 0);
        Find(host, "box").ZIndex.Value = 0;
        HeadlessTestHelpers.Render(3);
        Assert.That(Middle(0), Is.EqualTo(film));
        Assert.That(Middle(2), Is.Not.EqualTo(box));

        // The elements are from 3 to 27 px on rows of 25 px.
        (int, int, int) Middle(int row) => At((row * 25) + 12);
        (int, int, int) At(int y) => ReadPixel(host, host.Content.TranslatePoint(new AvaPoint(15, y), host.Window)!.Value);
    }

    // The color in the middle of the element's height.
    private static (int R, int G, int B) Pixel(TimelineTestHost host, string name, double x)
    {
        Border border = View(host, name).border;
        return ReadPixel(host, border.TranslatePoint(new AvaPoint(x, border.Bounds.Height / 2), host.Window)!.Value);
    }

    private static (int R, int G, int B) ReadPixel(TimelineTestHost host, AvaPoint point)
    {
        using WriteableBitmap frame = host.Window.CaptureRenderedFrame()!;
        return HeadlessTestHelpers.ReadPixel(frame, new PixelPoint((int)point.X, (int)point.Y));
    }

    private static double GetBrightness((int R, int G, int B) color) => color.R + color.G + color.B;
}
