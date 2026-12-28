using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using BtlMatrix = Beutl.Graphics.Matrix;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using RelativePoint = Beutl.Graphics.RelativePoint;
using RelativeUnit = Beutl.Graphics.RelativeUnit;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

// The line of a gradient and its colors in the preview, while the window of the brush is open.
[TestFixture, NonParallelizable]
public sealed class PreviewGradientTests
{
    private static T WithStops<T>(T brush, params (Color Color, float Offset)[] stops) where T : GradientBrush
    {
        brush.GradientStops.AddRange((stops.Length == 0 ? [(Colors.Red, 0f), (Colors.Lime, 0.5f), (Colors.Blue, 1f)] : stops)
            .Select(stop => new GradientStop(stop.Color, stop.Offset)));
        return brush;
    }

    private static LinearGradientBrush Linear(float x1, float y1, float x2, float y2) => WithStops(new LinearGradientBrush
    {
        StartPoint = { Value = new RelativePoint(x1, y1, RelativeUnit.Relative) },
        EndPoint = { Value = new RelativePoint(x2, y2, RelativeUnit.Relative) },
    });

    private static RectShape Shape(Brush brush, params Transform[] transforms)
    {
        RectShape shape = PreviewEditingHost.Rect(600, 300, fill: brush);
        ((TransformGroup)shape.Transform.Value!).Children.AddRange(transforms);
        return shape;
    }

    // Each has its start, its middle and its end inside of what it fills.
    private static readonly Dictionary<string, Func<Drawable>> s_drawn = new()
    {
        ["linear"] = () => Shape(Linear(0.2f, 0.3f, 0.8f, 0.6f)),
        ["linear in pixels"] = () => Shape(WithStops(new LinearGradientBrush
        {
            StartPoint = { Value = new RelativePoint(100, 40, RelativeUnit.Absolute) },
            EndPoint = { Value = new RelativePoint(420, 260, RelativeUnit.Absolute) },
        })),
        ["turned, scaled and moved"] = () => Shape(
            Linear(0.2f, 0.3f, 0.8f, 0.6f), new TranslateTransform(80, -40), new RotationTransform(25), new ScaleTransform(120, 80)),
        ["mirrored"] = () => Shape(Linear(0.2f, 0.3f, 0.8f, 0.6f), new ScaleTransform(-100, 100)),
        ["a brush that is turned"] = () =>
        {
            LinearGradientBrush brush = Linear(0.3f, 0.5f, 0.7f, 0.5f);
            brush.Transform.Value = new RotationTransform(40);
            brush.TransformOrigin.Value = RelativePoint.Center;
            return Shape(brush);
        },
        ["with a stroke"] = () =>
        {
            RectShape shape = Shape(Linear(0.2f, 0.3f, 0.8f, 0.6f));
            shape.Pen.Value = new Pen { Brush = { Value = new SolidColorBrush(Colors.White) }, Thickness = { Value = 40 } };
            return shape;
        },
        ["radial"] = () => Shape(WithStops(new RadialGradientBrush { Radius = { Value = 30 } })),
        ["radial beside the middle"] = () => Shape(WithStops(new RadialGradientBrush
        {
            Center = { Value = new RelativePoint(0.4f, 0.6f, RelativeUnit.Relative) },
            GradientOrigin = { Value = new RelativePoint(0.35f, 0.5f, RelativeUnit.Relative) },
            Radius = { Value = 30 },
        }), new ScaleTransform(110, 70)),
        ["conic"] = () => Shape(WithStops(new ConicGradientBrush { Angle = { Value = 30 } })),
        ["conic and mirrored"] = () => Shape(WithStops(new ConicGradientBrush { Angle = { Value = 30 } }), new ScaleTransform(-100, 100)),
        ["text"] = () => Letters(false, WritingMode.HorizontalTb),
        ["text by letters"] = () => Letters(true, WritingMode.HorizontalTb),
        ["vertical text"] = () => Letters(false, WritingMode.VerticalRl),
    };

    [AvaloniaTest]
    public async Task The_line_follows_a_transform_that_the_brush_takes_from_another_object()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0.2f, 0.5f, 0.6f, 0.5f);
        var followed = new TranslateTransform(100, 0);
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient), () => PreviewEditingHost.Rect(80, 80, -560, -280));
        ((TransformGroup)((Drawable)host.Elements[1].Objects.Single()).Transform.Value!).Children.Add(followed);
        gradient.Transform.Expression = new ReferenceExpression<Transform?>(followed.Id.Value);
        await OpenFillAsync(host);
        Point start = host.View.gradientOverlay.Shown!.From / host.View.transformHandlesOverlay.FrameScale;
        Assert.That((start.X, start.Y), Is.EqualTo((340 + 120 + 100, 360)).Within(0.5));
    }

    // Spaces are drawn apart from the letters after a tag, and have no box.
    [AvaloniaTest]
    public async Task A_text_that_starts_with_a_space_has_a_line([Values] bool split)
    {
        TestGpu.RequireAnyDevice();
        TextBlock text = PreviewEditingHost.Text(" <b>AVIVA</b>", 160);
        text.Fill.Value = Linear(0, 0.5f, 1, 0.5f);
        text.SplitByCharacters.Value = split;
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => text);
        host.Player.SelectHere(() => host.Selection.SelectOnly([host.Elements[0]]));
        await host.RenderAsync();
        await host.PressBarAsync(PreviewAction.Fill);
        await host.RenderAsync();
        Assert.That(host.View.gradientOverlay.Shown, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task The_cursor_over_a_color_goes_and_that_of_a_tool_stays()
    {
        TestGpu.RequireAnyDevice();
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(Linear(0, 0.5f, 1, 0.5f)));
        await OpenFillAsync(host);
        double beside = 20 / host.View.transformHandlesOverlay.FrameScale;
        Point color = host.ToWindow(new Point(340 + 300, 360 - beside)), away = host.ToWindow(new Point(100, 100));
        host.Window.MouseMove(color);
        Assert.That(host.View.framePanel.Cursor, Is.SameAs(Cursors.Hand));
        host.Window.MouseMove(away);
        Assert.That(host.View.framePanel.Cursor, Is.Null);

        host.Window.MouseMove(color);
        host.Player.SelectPreviewTool(PreviewTool.Crop);
        HeadlessTestHelpers.Render(2);
        host.Window.MouseMove(away);
        host.Window.MouseMove(color);
        Assert.That(host.View.framePanel.Cursor, Is.SameAs(Cursors.Cross));
    }

    // Letters that are full boxes. The line starts in the first one, and goes over the one in the middle to the last one.
    private static TextBlock Letters(bool split, WritingMode mode)
    {
        TextBlock text = PreviewEditingHost.Text("000\n0\n000", 160);
        text.FontFamily.Value = new FontFamily(PreviewEditingHost.BoxFont);
        text.Fill.Value = Linear(0.2f, 0.15f, 0.8f, 0.85f);
        text.TextAlignment.Value = TextAlignment.Center;
        text.SplitByCharacters.Value = split;
        text.WritingMode.Value = mode;
        return text;
    }

    public static IEnumerable<string> Drawn => s_drawn.Keys;

    [AvaloniaTest]
    public async Task The_line_lies_where_the_gradient_is_drawn([ValueSource(nameof(Drawn))] string name)
    {
        TestGpu.RequireAnyDevice();
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => s_drawn[name]());
        await host.AddBoxFontAsync();
        await OpenFillAsync(host);
        GradientOverlay.Content shown = host.View.gradientOverlay.Shown!;

        using SKBitmap frame = await DrawAsync(host);
        await host.CaptureAsync($"gradient-{name.Replace(' ', '-')}");
        double scale = host.View.transformHandlesOverlay.FrameScale;
        Assert.Multiple(() =>
        {
            // The ends are the outermost points that have the color of the end.
            foreach ((double offset, SKColor expected) in (IEnumerable<(double, SKColor)>)[(0.001, SKColors.Red), (0.5, SKColors.Lime), (0.999, SKColors.Blue)])
            {
                Point at = host.View.gradientOverlay.PointOnLine(shown, offset) / scale;
                SKColor drawn = frame.GetPixel((int)at.X, (int)at.Y);
                Assert.That(
                    Math.Abs(drawn.Red - expected.Red) + Math.Abs(drawn.Green - expected.Green) + Math.Abs(drawn.Blue - expected.Blue),
                    Is.LessThan(110), $"{offset} at {at} is {drawn}");
            }
        });
    }

    private static async Task<SKBitmap> DrawAsync(PreviewEditingHost host)
    {
        using Beutl.Media.Bitmap frame = await host.Player.DrawFrameAtFullScale();
        string path = Path.Combine(TestShell.NewWorkspace("pictures"), $"{Guid.NewGuid():N}.png");
        frame.Save(path, EncodedImageFormat.Png);
        return SKBitmap.Decode(path);
    }

    [AvaloniaTest]
    public async Task The_line_takes_the_place_of_the_handles_while_the_window_is_open()
    {
        TestGpu.RequireAnyDevice();
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(Linear(0, 0, 1, 1)));
        await host.PressAsync(PreviewEditingHost.Middle);
        GradientOverlay overlay = host.View.gradientOverlay;
        Assert.That((overlay.Shown, host.View.transformHandlesOverlay.HidesHandles, host.ShowsBar), Is.EqualTo(((object?)null, false, true)));

        await host.PressBarAsync(PreviewAction.Fill);
        await host.RenderAsync();
        Assert.That((overlay.Shown is not null, host.View.transformHandlesOverlay.HidesHandles, host.ShowsBar), Is.EqualTo((true, true, false)));

        // A press beside the line is still for the object.
        BrushEditorViewModel brush = OpenBrushOf(host)!;
        await host.PressAsync(PreviewEditingHost.Middle + new Vector(200, -100));
        Assert.That((overlay.Shown is not null, brush.IsWindowOpen.Value), Is.EqualTo((true, true)));

        brush.RequestedWindow.Value = false;
        await host.RenderAsync();
        Assert.That((overlay.Shown, host.View.transformHandlesOverlay.HidesHandles, host.ShowsBar), Is.EqualTo(((object?)null, false, true)));
    }

    [AvaloniaTest]
    public async Task Escape_closes_the_window_and_then_leaves_the_object()
    {
        TestGpu.RequireAnyDevice();
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(Linear(0, 0, 1, 1)));
        await OpenFillAsync(host);
        BrushEditorViewModel brush = OpenBrushOf(host)!;
        await host.PressAsync(PreviewEditingHost.Middle + new Vector(200, -100));
        await host.PressKeyAsync(Key.Escape);
        Assert.That((brush.IsWindowOpen.Value, host.Selection.SelectedElements.Count), Is.EqualTo((false, 1)));

        await host.PressKeyAsync(Key.Escape);
        Assert.That(host.Selection.SelectedElements, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Another_kind_of_brush_has_no_line()
    {
        TestGpu.RequireAnyDevice();
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(new SolidColorBrush(Colors.Teal)));
        await OpenFillAsync(host);
        Assert.That((host.View.gradientOverlay.Shown, host.ShowsBar), Is.EqualTo(((object?)null, true)));

        OpenBrushOf(host)!.SetValue(((Shape)Object(host)).Fill.Value, Linear(0, 0, 1, 0));
        await host.RenderAsync();
        Assert.That((host.View.gradientOverlay.Shown is not null, host.ShowsBar), Is.EqualTo((true, false)));
    }

    [AvaloniaTest]
    public async Task The_ends_go_where_they_are_dragged_in_one_step()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0.2f, 0.5f, 0.8f, 0.5f);
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient));
        await OpenFillAsync(host);
        int steps = host.History.UndoCount;

        // The shape is 600 by 300 in the middle of a frame of 1280 by 720.
        await DragAsync(host, new Point(340 + 480, 360), new Point(340 + 450, 210 + 240));
        Assert.Multiple(() =>
        {
            Assert.That(gradient.EndPoint.Value.Point.X, Is.EqualTo(0.75).Within(0.003));
            Assert.That(gradient.EndPoint.Value.Point.Y, Is.EqualTo(0.8).Within(0.004));
            Assert.That(gradient.StartPoint.Value, Is.EqualTo(new RelativePoint(0.2f, 0.5f, RelativeUnit.Relative)));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
        });
        await host.CaptureAsync("gradient-dragged");

        // Nearly level it is level, and with the Shift key it is at a multiple of 45 degrees.
        await DragAsync(host, new Point(340 + 450, 210 + 240), new Point(340 + 540, 362));
        Assert.That(gradient.EndPoint.Value.Point.Y, Is.EqualTo(0.5).Within(1e-4));
        await DragAsync(host, new Point(340 + 540, 360), new Point(340 + 250, 460), RawInputModifiers.Shift);
        float dx = (gradient.EndPoint.Value.Point.X - 0.2f) * 600, dy = (gradient.EndPoint.Value.Point.Y - 0.5f) * 300;
        Assert.That(dx, Is.EqualTo(dy).Within(0.05).And.GreaterThan(60));

        await DragAsync(host, new Point(340 + 120, 360), new Point(340 + 60, 300));
        Assert.That(gradient.StartPoint.Value.Point.X, Is.EqualTo(0.1).Within(0.003));

        for (int i = 0; i < 4; i++) host.History.Undo();
        Assert.That((gradient.StartPoint.Value.Point.X, gradient.EndPoint.Value.Point), Is.EqualTo((0.2f, new Beutl.Graphics.Point(0.8f, 0.5f))));
    }

    [AvaloniaTest]
    public async Task Colors_are_moved_past_each_other_added_on_the_line_and_removed_away_from_it()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0, 0.5f, 1, 0.5f);
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient));
        await OpenFillAsync(host);
        BrushEditorViewModel brush = OpenBrushOf(host)!;
        double beside = 20 / host.View.transformHandlesOverlay.FrameScale;
        int steps = host.History.UndoCount;

        // The colors are above the line, 20 px of the screen from it.
        await DragAsync(host, new Point(340 + 300, 360 - beside), new Point(340 + 150, 360 - beside));
        Assert.Multiple(() =>
        {
            Assert.That(Offsets(gradient), Is.EqualTo(new[] { 0, 0.25, 1 }).Within(0.003));
            Assert.That(brush.SelectedStop.Value, Is.EqualTo(1));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
        });

        await DragAsync(host, new Point(340 + 150, 360 - beside), new Point(340 + 598, 360 - beside));
        await DragAsync(host, new Point(340, 360 - beside), new Point(340 + 300, 360 - beside));
        Assert.That(gradient.GradientStops.Select(stop => stop.Color.Value), Is.EqualTo(new[] { Colors.Red, Colors.Lime, Colors.Blue }));
        Assert.That(Offsets(gradient), Is.EqualTo(new[] { 0.5, 0.997, 1 }).Within(0.004));

        // A press on the line adds a color that changes nothing yet, and goes on as a drag of it.
        await DragAsync(host, new Point(340 + 450, 360), new Point(340 + 60, 360));
        Assert.Multiple(() =>
        {
            Assert.That(Offsets(gradient), Is.EqualTo(new[] { 0.1, 0.5, 0.997, 1 }).Within(0.004));
            Assert.That(brush.SelectedStop.Value, Is.Zero, "It passed the first one, and is still the selected one.");
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 4));
        });
        await host.CaptureAsync("gradient-four-colors");

        Point stop = host.ToWindow(new Point(340 + 60, 360 - beside));
        host.Window.MouseDown(stop, MouseButton.Left);
        host.Window.MouseMove(stop + new Vector(30, -90), RawInputModifiers.LeftMouseButton);
        Assert.That(host.View.gradientOverlay.IsStopLeaving, Is.True);
        await host.CaptureAsync("gradient-leaving");
        host.Window.MouseUp(stop + new Vector(30, -90), MouseButton.Left);
        await host.RenderAsync();
        Assert.That(Offsets(gradient), Is.EqualTo(new[] { 0.5, 0.997, 1 }).Within(0.004));
        Assert.That(host.History.UndoCount, Is.EqualTo(steps + 5));

        host.History.Undo();
        Assert.That(gradient.GradientStops, Has.Count.EqualTo(4));
    }

    [AvaloniaTest]
    public async Task The_delete_key_takes_the_marked_color_and_not_the_object()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0, 0.5f, 1, 0.5f);
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient));
        await OpenFillAsync(host);
        double beside = 20 / host.View.transformHandlesOverlay.FrameScale;
        int steps = host.History.UndoCount;
        await host.PressAsync(new Point(340 + 300, 360 - beside));
        Assert.That((OpenBrushOf(host)!.SelectedStop.Value, host.History.UndoCount), Is.EqualTo((1, steps)), "A click only marks it.");

        for (int i = 0; i < 2; i++) await host.PressKeysAsync(PreviewAction.Delete);
        Assert.Multiple(() =>
        {
            Assert.That(gradient.GradientStops.Select(stop => stop.Color.Value), Is.EqualTo(new[] { Colors.Red, Colors.Blue }));
            Assert.That(host.Editor.Scene.Children, Is.EqualTo(host.Elements));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
        });
        host.History.Undo();
        Assert.That(gradient.GradientStops, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    public async Task The_marked_color_stays_the_same_one_when_the_window_moves_it_past_another()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0, 0.5f, 1, 0.5f);
        gradient.GradientStops[0].Offset.Value = 0.3f;
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient));
        await OpenFillAsync(host);
        BrushEditorViewModel brush = OpenBrushOf(host)!;
        double beside = 20 / host.View.transformHandlesOverlay.FrameScale;
        await host.PressAsync(new Point(340 + 300, 360 - beside));

        GradientStopsSlider slider = host.Window.OpenedPopups.SelectMany(popup => popup.Child!.GetVisualDescendants()).OfType<GradientStopsSlider>().Single();
        Thumb[] thumbs = [.. slider.GetVisualDescendants().OfType<Thumb>().OrderBy(thumb => thumb.TranslatePoint(default, slider)!.Value.X)];
        TopLevel window = TopLevel.GetTopLevel(slider)!;
        Point from = CenterOf(thumbs[1]), to = CenterOf(thumbs[0]) - new Vector(20, 0);
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        for (int i = 1; i <= 4; i++) window.MouseMove(from + ((to - from) * i / 4), RawInputModifiers.LeftMouseButton);
        window.MouseUp(to, MouseButton.Left);
        await host.RenderAsync();
        Assert.That(gradient.GradientStops[0].Offset.Value, Is.LessThan(0.3));
        Assert.Multiple(() =>
        {
            Assert.That(gradient.GradientStops.Select(stop => stop.Color.Value), Is.EqualTo(new[] { Colors.Lime, Colors.Red, Colors.Blue }));
            Assert.That(brush.SelectedStop.Value, Is.Zero);
            Assert.That(host.View.gradientOverlay.Shown!.Selected, Is.Zero);
        });

        brush.FlipGradient();
        await host.RenderAsync();
        Assert.That(gradient.GradientStops[brush.SelectedStop.Value].Color.Value, Is.EqualTo(Colors.Lime), "also after the button that flips them");
        await host.PressAsync(PreviewEditingHost.Middle + new Vector(200, -100));
        await host.PressKeysAsync(PreviewAction.Delete);
        Assert.That(gradient.GradientStops.Select(stop => stop.Color.Value), Is.EqualTo(new[] { Colors.Blue, Colors.Red }));

        Point CenterOf(Visual visual) => visual.TranslatePoint(new Rect(visual.Bounds.Size).Center, window)!.Value;
    }

    [AvaloniaTest]
    public async Task The_window_and_the_line_go_when_another_object_is_pressed()
    {
        TestGpu.RequireAnyDevice();
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(
            () => Shape(Linear(0, 0.5f, 1, 0.5f)), () => PreviewEditingHost.Rect(80, 80, -560, -280));
        await OpenFillAsync(host);
        BrushEditorViewModel brush = OpenBrushOf(host)!;
        await host.PressAsync(new Point(80, 80));
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(host.Selection.SelectedElements.Single(), Is.SameAs(host.Elements[1]));
            Assert.That(brush.IsWindowOpen.Value, Is.False);
            Assert.That(OpenBrushOf(host), Is.Null);
            Assert.That(host.View.gradientOverlay.Shown, Is.Null);
            Assert.That(host.View.transformHandlesOverlay.HidesHandles, Is.False);
            Assert.That(host.ShowsBar, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task The_last_two_colors_stay_and_Escape_takes_a_drag_back()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0, 0.5f, 1, 0.5f);
        gradient.GradientStops.RemoveAt(1);
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient));
        await OpenFillAsync(host);
        double beside = 20 / host.View.transformHandlesOverlay.FrameScale;
        await DragAsync(host, new Point(340, 360 - beside), new Point(340 + 300, 60));
        Assert.That(Offsets(gradient), Is.EqualTo(new[] { 0.5, 1 }).Within(0.004));

        int steps = host.History.UndoCount;
        Point from = host.ToWindow(new Point(340 + 600, 360));
        host.Window.MouseDown(from, MouseButton.Left);
        host.Window.MouseMove(from + new Vector(-50, 60), RawInputModifiers.LeftMouseButton);
        Assert.That(gradient.EndPoint.Value.Point.X, Is.LessThan(0.95));
        host.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        host.Window.MouseUp(from + new Vector(-50, 60), MouseButton.Left);
        await host.RenderAsync();
        Assert.That((gradient.EndPoint.Value.Point.X, host.History.UndoCount), Is.EqualTo((1f, steps)));
        Assert.That(host.View.gradientOverlay.Shown!.Placement.To.X, Is.EqualTo(600).Within(0.01));
    }

    [AvaloniaTest]
    public async Task A_radial_gradient_moves_as_a_whole_and_keeps_its_handle_where_it_was_released()
    {
        TestGpu.RequireAnyDevice();
        var gradient = WithStops(new RadialGradientBrush { Radius = { Value = 25 } });
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient));
        await OpenFillAsync(host);

        await DragAsync(host, new Point(640, 360), new Point(580, 330));
        Assert.That(gradient.Center.Value.Point.X, Is.EqualTo(0.4).Within(0.003));
        Assert.That(gradient.GradientOrigin.Value, Is.EqualTo(gradient.Center.Value));

        // The radius is 25 % of 600.
        await DragAsync(host, new Point(580 + 150, 330), new Point(580, 330 + 240));
        Assert.That(gradient.Radius.Value, Is.EqualTo(40).Within(0.4));
        Avalonia.Point end = host.View.gradientOverlay.Shown!.To / host.View.transformHandlesOverlay.FrameScale;
        Assert.That(end.Y, Is.EqualTo(570).Within(1.5));
        await host.CaptureAsync("gradient-radial-dragged");
    }

    [AvaloniaTest]
    public async Task The_hand_of_a_conic_gradient_turns_it()
    {
        TestGpu.RequireAnyDevice();
        var gradient = WithStops(new ConicGradientBrush());
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient));
        await OpenFillAsync(host);
        GradientOverlay overlay = host.View.gradientOverlay;
        double scale = host.View.transformHandlesOverlay.FrameScale;

        Point hand = overlay.GetEnd(overlay.Shown!) / scale;
        Assert.That((hand.X, hand.Y), Is.EqualTo((640, 360 - 51.5 / scale)).Within(1), "above the center at 0 degrees");
        await DragAsync(host, hand, new Point(760, 362));
        Assert.That(gradient.Angle.Value, Is.EqualTo(90), "nearly level it is level");

        // The colors are on a circle around the hand, and go around it with the pointer. The one in the middle is to the left now.
        double reach = 640 - (overlay.GetStop(overlay.Shown!, 0.5).X / scale);
        await DragAsync(host, new Point(640 - reach, 360), new Point(640, 360 - reach));
        Assert.That(Offsets(gradient), Is.EqualTo(new[] { 0, 0.75, 1 }).Within(0.01));

        await DragAsync(host, new Point(640, 360), new Point(700, 300));
        Assert.That(gradient.Center.Value.Point.X, Is.EqualTo(0.6).Within(0.003));
        Assert.That(gradient.Angle.Value, Is.EqualTo(90));
        await host.CaptureAsync("gradient-conic-dragged");
    }

    [AvaloniaTest]
    public async Task The_stroke_has_a_line_too_and_an_animated_end_is_changed_at_the_playhead()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0, 0.5f, 1, 0.5f);
        var animation = new KeyFrameAnimation<RelativePoint>();
        animation.KeyFrames.Add(new KeyFrame<RelativePoint> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = new(1, 0.5f, RelativeUnit.Relative) } });
        animation.KeyFrames.Add(new KeyFrame<RelativePoint> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = new(0.5f, 0.5f, RelativeUnit.Relative) } });
        gradient.EndPoint.SetKeyFrameAnimation(animation);
        var pen = new Pen { Brush = { Value = gradient }, Thickness = { Value = 30 } };
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() =>
        {
            RectShape shape = Shape(new SolidColorBrush(Colors.Black));
            shape.Pen.Value = pen;
            return shape;
        });
        await host.PressAsync(PreviewEditingHost.Middle);
        host.Editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(1));
        await host.RenderAsync();

        using var brush = new BrushEditorViewModel((IPropertyAdapter<Brush?>)PropertyAdapterFactory.CreateAdapter(pen.Brush, pen));
        brush.Accept(new Visitor(host));
        host.Editor.GetRequiredService<OpenBrush>().Open(brush);
        await host.RenderAsync();
        Assert.That(host.View.gradientOverlay.Shown!.Placement.To.X, Is.EqualTo(450).Within(1), "halfway between the keyframes");

        await DragAsync(host, new Point(340 + 450, 360), new Point(340 + 540, 360));
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(3));
            Assert.That(((KeyFrame<RelativePoint>)animation.KeyFrames[1]).Value.Value.Point.X, Is.EqualTo(0.9).Within(0.003));
        });
    }

    // The letters have a color of their own, but not a stroke.
    [AvaloniaTest]
    public async Task The_stroke_of_letters_with_a_color_tag_has_a_line()
    {
        TestGpu.RequireAnyDevice();
        var pen = new Pen { Brush = { Value = Linear(0, 0.5f, 1, 0.5f) }, Thickness = { Value = 12 } };
        TextBlock text = PreviewEditingHost.Text("<#ff0000>AVIVA</#>", 160);
        text.Pen.Value = pen;
        text.Fill.Value = Linear(0, 0.5f, 1, 0.5f);
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => text);
        await OpenFillAsync(host);
        Assert.That(
            (host.View.gradientOverlay.Shown, host.View.transformHandlesOverlay.HidesHandles, host.ShowsBar), Is.EqualTo(((object?)null, false, true)),
            "The fill of the text is not seen, so that it leaves the handles.");

        using var brush = new BrushEditorViewModel((IPropertyAdapter<Brush?>)PropertyAdapterFactory.CreateAdapter(pen.Brush, pen));
        brush.Accept(new Visitor(host));
        host.Editor.GetRequiredService<OpenBrush>().Open(brush);
        await host.RenderAsync();
        Assert.That(host.View.gradientOverlay.Shown!.Placement.To.X - host.View.gradientOverlay.Shown.Placement.From.X, Is.GreaterThan(300));
    }

    [AvaloniaTest]
    public async Task A_color_that_an_expression_places_stays_there_and_is_passed_where_it_is_seen()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0, 0.5f, 1, 0.5f);
        gradient.GradientStops[1].Offset.Value = 0.1f;
        gradient.GradientStops[1].Offset.Expression = Expression.Create<float>("0.5f");
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient));
        await OpenFillAsync(host);
        double beside = 20 / host.View.transformHandlesOverlay.FrameScale;

        await DragAsync(host, new Point(340, 360 - beside), new Point(340 + 150, 360 - beside));
        Assert.That(gradient.GradientStops.Select(stop => stop.Color.Value), Is.EqualTo(new[] { Colors.Red, Colors.Lime, Colors.Blue }));
        Assert.That(gradient.GradientStops[0].Offset.Value, Is.EqualTo(0.25).Within(0.003));

        int steps = host.History.UndoCount;
        await DragAsync(host, new Point(340 + 300, 360 - beside), new Point(340 + 400, 360 - beside));
        Assert.That((gradient.GradientStops[1].Offset.Value, host.History.UndoCount), Is.EqualTo((0.1f, steps)), "the one with the expression");

        await DragAsync(host, new Point(340 + 150, 360 - beside), new Point(340 + 420, 360 - beside));
        Assert.That(gradient.GradientStops.Select(stop => stop.Color.Value), Is.EqualTo(new[] { Colors.Lime, Colors.Red, Colors.Blue }));
    }

    private sealed class Visitor(PreviewEditingHost host) : IPropertyEditorContextVisitor, IServiceProvider
    {
        public void Visit(IPropertyEditorContext context)
        {
        }

        public object? GetService(Type serviceType)
            => serviceType == typeof(Beutl.ProjectSystem.Element) ? host.Elements[0]
                : serviceType == typeof(EngineObject) ? Object(host)
                : host.Editor.GetService(serviceType);
    }

    [AvaloniaTest]
    public async Task The_gradient_of_a_locked_element_stays_as_it_is()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0, 0.5f, 1, 0.5f);
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Shape(gradient));
        await OpenFillAsync(host);
        host.Elements[0].IsLocked.Value = true;
        int steps = host.History.UndoCount;
        await DragAsync(host, new Point(340 + 600, 360), new Point(800, 300));
        await DragAsync(host, new Point(600, 360), new Point(500, 360));
        Assert.That((gradient.EndPoint.Value.Point.X, gradient.GradientStops.Count, host.History.UndoCount), Is.EqualTo((1f, 3, steps)));
    }

    [AvaloniaTest]
    public async Task An_end_that_an_expression_or_a_locked_element_gives_is_shown_where_it_is_drawn_and_stays_there()
    {
        TestGpu.RequireAnyDevice();
        LinearGradientBrush gradient = Linear(0, 0.5f, 1, 0.5f), followed = Linear(0.25f, 0.5f, 1, 0.5f);
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(
            () => Shape(gradient), () => PreviewEditingHost.Rect(80, 80, -560, -280, followed));
        gradient.StartPoint.Expression = new ReferenceExpression<RelativePoint>(followed.Id.Value, nameof(LinearGradientBrush.StartPoint));
        gradient.EndPoint.Expression = Expression.Create<RelativePoint>(
            "new Beutl.Graphics.RelativePoint(0.75f, 0.5f, Beutl.Graphics.RelativeUnit.Relative)");
        await OpenFillAsync(host);
        GradientPlacement Placed() => host.View.gradientOverlay.Shown!.Placement;
        Assert.That((Placed().From.X, Placed().To.X), Is.EqualTo((150f, 450f)));

        // The end of the links is edited.
        await DragAsync(host, new Point(340 + 150, 360), new Point(340 + 60, 360));
        Assert.That((gradient.StartPoint.Value.Point.X, followed.StartPoint.Value.Point.X), Is.EqualTo((0, 0.1)).Within(0.003));

        host.Elements[1].IsLocked.Value = true;
        host.History.Commit();
        int steps = host.History.UndoCount;
        await DragAsync(host, new Point(340 + 60, 360), new Point(340 + 200, 360));
        await DragAsync(host, new Point(340 + 450, 360), new Point(340 + 550, 360));
        Assert.Multiple(() =>
        {
            Assert.That(followed.StartPoint.Value.Point.X, Is.EqualTo(0.1).Within(0.003));
            Assert.That(gradient.EndPoint.Value.Point.X, Is.EqualTo(1));
            Assert.That((Placed().From.X, Placed().To.X), Is.EqualTo((60f, 450f)).Within(2));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps));
        });
    }

    // The handles of an effect are not there either while the line is.
    [AvaloniaTest]
    public async Task A_hidden_handle_of_an_effect_is_not_pressed()
    {
        TestGpu.RequireAnyDevice();
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() =>
        {
            RectShape shape = Shape(Linear(0, 0.5f, 1, 0.5f));
            ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(new CornerPin());
            return shape;
        });
        await OpenFillAsync(host);
        TransformHandlesOverlay overlay = host.View.transformHandlesOverlay;
        host.Selection.Select(((FilterEffectGroup)Object(host).FilterEffect.Value!).Children.Single());
        await host.RenderAsync();
        Point corner = new Point(340, 210) * overlay.FrameScale;
        Assert.That((overlay.HidesHandles, overlay.HitTestEditingHandle(corner)), Is.EqualTo((true, ((IEditingHandleProvider, EditingHandle)?)null)));

        OpenBrushOf(host)!.RequestedWindow.Value = false;
        await host.RenderAsync();
        Assert.That((overlay.HidesHandles, overlay.HitTestEditingHandle(corner) is not null), Is.EqualTo((false, true)));
    }

    private static double[] Offsets(GradientBrush brush) => [.. brush.GradientStops.Select(stop => (double)stop.Offset.Value)];

    private static Drawable Object(PreviewEditingHost host) => (Drawable)host.Elements[0].Objects.Single();

    private static BrushEditorViewModel? OpenBrushOf(PreviewEditingHost host) => host.Editor.GetRequiredService<OpenBrush>().Current.Value;

    private static async Task OpenFillAsync(PreviewEditingHost host)
    {
        await host.PressAsync(PreviewEditingHost.Middle);
        await host.PressBarAsync(PreviewAction.Fill);
        await host.RenderAsync();
        Assert.That(OpenBrushOf(host), Is.Not.Null);
    }

    private static async Task DragAsync(PreviewEditingHost host, Point from, Point to, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Point start = host.ToWindow(from), end = host.ToWindow(to);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left, modifiers);
        host.Window.MouseMove(start + ((end - start) / 2), RawInputModifiers.LeftMouseButton | modifiers);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton | modifiers);
        host.Window.MouseUp(end, MouseButton.Left, modifiers);
        await host.RenderAsync();
    }
}
