using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.ObjectPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.Threading;
using FluentAvalonia.UI.Controls;
using Moq;
using Point = Avalonia.Point;
using RelativePoint = Beutl.Graphics.RelativePoint;
using RelativeUnit = Beutl.Graphics.RelativeUnit;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

// The window of a brush, which the field of a fill opens: the kinds, the colors, the fields and the page behind.
public sealed partial class ElementPanelTests
{
    private static readonly Func<Brush>[] s_brushes =
    [
        () => new SolidColorBrush(Color.FromArgb(128, 255, 0, 0)) { Opacity = { Value = 50 } },
        () => WithStops(new LinearGradientBrush()),
        () => WithStops(new RadialGradientBrush()),
        () => WithStops(new ConicGradientBrush()),
        () => new DrawableBrush(),
        () => new DrawableBrush { Drawable = { Value = new EllipseShape() } },
        () => new PerlinNoiseBrush { Octaves = { Value = 5 } },
        () => new BrushPresenter(),
        () => new FallbackBrush { Json = new JsonObject { ["$type"] = "[Some.Extension]Some:StripeBrush", ["Stripes"] = 3 } },
    ];

    // Whether the window has a tab for the brush or not.
    [AvaloniaTest]
    public async Task Looking_at_a_brush_in_its_window_changes_nothing([Range(0, 8)] int index)
    {
        Brush brush = s_brushes[index]();
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(brush));
        string before = CoreSerializer.SerializeToJsonString(panel.Object);
        int steps = panel.History.UndoCount;

        var window = new BrushWindow(panel);
        if (window.Presenter.Details is not null)
        {
            window.Click("DetailsButton");
            window.Click("BackButton");
        }

        window.Click("CloseButton");
        Assert.Multiple(() =>
        {
            Assert.That(window.IsOpen, Is.False);
            Assert.That(((RectShape)panel.Object).Fill.Value, Is.SameAs(brush));
            Assert.That(CoreSerializer.SerializeToJsonString(panel.Object), Is.EqualTo(before));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps));
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Each_tab_of_the_window_makes_a_brush_of_its_kind_in_one_step()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(null));
        var shape = (RectShape)panel.Object;
        var window = new BrushWindow(panel);
        int steps = panel.History.UndoCount;
        var made = new List<Type?>();
        foreach (int kind in new[] { 1, 2, 3, 4, 0 })
        {
            window.Choose("KindTabs", kind);
            made.Add(shape.Fill.Value?.GetType());
            Assert.That((window.Part<TabStrip>("KindTabs").SelectedIndex, panel.History.UndoCount), Is.EqualTo((kind, ++steps)));
        }

        Assert.That(made, Is.EqualTo(new[]
        {
            typeof(SolidColorBrush), typeof(LinearGradientBrush), typeof(DrawableBrush), typeof(PerlinNoiseBrush), null,
        }));

        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        var noise = (PerlinNoiseBrush)shape.Fill.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(window.Part<TabStrip>("KindTabs").SelectedIndex, Is.EqualTo(4), "The tabs follow an undo.");
            Assert.That(new[] { noise.BaseFrequencyX.Value, noise.BaseFrequencyY.Value, noise.Octaves.Value }, Is.All.GreaterThan(0),
                "A new noise is one that shows.");
        });
    }

    [AvaloniaTest]
    public async Task The_next_gradient_is_of_the_type_the_last_one_had_and_a_change_of_type_keeps_the_stops()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(WithStops(new LinearGradientBrush())));
        var shape = (RectShape)panel.Object;
        var window = new BrushWindow(panel);
        Assert.That(window.Part<Button>("RotateButton").IsEnabled, Is.True);

        window.Choose("GradientTypeTabs", 1);
        Assert.Multiple(() =>
        {
            Assert.That(shape.Fill.Value, Is.TypeOf<RadialGradientBrush>());
            Assert.That(StopsOf(shape.Fill.Value), Is.EqualTo(new[] { (0f, Colors.Red), (0.25f, Colors.Lime), (1f, Colors.Blue) }));
            Assert.That(window.Part<Button>("RotateButton").IsEnabled, Is.False, "It looks the same however it is turned.");
        });

        window.Choose("KindTabs", 1);
        window.Choose("KindTabs", 2);
        Assert.That(shape.Fill.Value, Is.TypeOf<RadialGradientBrush>());
    }

    [AvaloniaTest]
    public async Task A_gradient_is_flipped_and_rotated_in_one_step_each()
    {
        var linear = WithStops(new LinearGradientBrush { StartPoint = { Value = At(0, 0.5f) }, EndPoint = { Value = At(1, 0.5f) } });
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(linear));
        var window = new BrushWindow(panel);
        int steps = panel.History.UndoCount;

        window.Click("FlipButton");
        Assert.That(StopsOf(linear), Is.EqualTo(new[] { (0f, Colors.Blue), (0.75f, Colors.Lime), (1f, Colors.Red) }));
        Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        panel.History.Undo();
        Assert.That(StopsOf(linear), Is.EqualTo(new[] { (0f, Colors.Red), (0.25f, Colors.Lime), (1f, Colors.Blue) }));

        window.Click("RotateButton");
        Assert.Multiple(() =>
        {
            Assert.That((linear.StartPoint.Value, linear.EndPoint.Value), Is.EqualTo((At(0.5f, 0), At(0.5f, 1))));
            Assert.That(window.Text(GraphicsStrings.Angle), Is.EqualTo("90"));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });
        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That((linear.StartPoint.Value, linear.EndPoint.Value), Is.EqualTo((At(0, 0.5f), At(1, 0.5f))));
            Assert.That(window.Text(GraphicsStrings.Angle), Is.EqualTo("0"));
        });

        window.Choose("GradientTypeTabs", 2);
        var conic = (ConicGradientBrush)((RectShape)panel.Object).Fill.Value!;
        conic.Angle.Value = 300;
        window.Click("RotateButton");
        Assert.That(conic.Angle.Value, Is.EqualTo(30));
    }

    // Around the middle of the line, and with the proportions of the object, which is twice as wide as high here.
    [AvaloniaTest]
    public async Task The_angle_of_a_linear_gradient_is_a_field_that_turns_its_line()
    {
        var linear = WithStops(new LinearGradientBrush { StartPoint = { Value = At(0, 0) }, EndPoint = { Value = At(1, 1) } });
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(linear));
        var window = new BrushWindow(panel);
        int steps = panel.History.UndoCount;
        Assert.That(window.Text(GraphicsStrings.Angle), Is.EqualTo("26.6"));

        panel.Type(window.Field(GraphicsStrings.Angle), "90");
        Assert.Multiple(() =>
        {
            Assert.That((linear.StartPoint.Value, linear.EndPoint.Value), Is.EqualTo((At(0.5f, 0), At(0.5f, 1))));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });

        linear.EndPoint.Value = At(1, 0);
        HeadlessTestHelpers.Render(3);
        Assert.That(window.Text(GraphicsStrings.Angle), Is.EqualTo("0"), "The field follows the points.");
    }

    // #6485: each step of a drag of the angle writes the two points, and the first one adds their keyframes on frame 22,
    // where the spline of each passes its end.
    [AvaloniaTest]
    public async Task A_drag_of_the_angle_next_to_where_the_spline_passes_its_end_ends_as_typing_its_last_angle_does()
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        float angle = 0;
        float[] dragged = await TurnAsync((panel, window) =>
        {
            Drag(panel, HeadlessTestHelpers.Center(window.Field(GraphicsStrings.Angle), panel.Window), new Vector(60, 0));
            angle = ((NumberEditorViewModel<float>)window.Field(GraphicsStrings.Angle).DataContext!).Value.Value;
        });
        float[] typed = await TurnAsync((panel, window) => panel.Type(window.Field(GraphicsStrings.Angle), $"{angle}"));

        Assert.That(dragged, Is.EqualTo(typed).Within(1e-3));

        // Turns the line of a gradient, and gives the points of its keyframes and the shares of their easings.
        async Task<float[]> TurnAsync(Action<Panel_, BrushWindow> turn)
        {
            static KeyFrameAnimation<RelativePoint> Moving(RelativePoint from, RelativePoint to) => new()
            {
                KeyFrames =
                {
                    new KeyFrame<RelativePoint> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = from } },
                    new KeyFrame<RelativePoint>
                    {
                        KeyTime = { Value = MediaTime.FromSeconds(2) },
                        Value = { Value = to },
                        Easing = { Value = new SplineEasing(0.34f, 1.56f, 0.64f, 1f) },
                    },
                },
            };
            var linear = WithStops(new LinearGradientBrush());
            linear.StartPoint.SetKeyFrameAnimation(Moving(At(0, 0), At(0, 0.5f)));
            linear.EndPoint.SetKeyFrameAnimation(Moving(At(1, 1), At(1, 0.5f)));
            using Panel_ panel = await Panel_.OpenAsync(() => Filled(linear));
            Beutl.Controls.ControlConfiguration.SetConfiguration(panel.Window, TestShell.Configuration);
            panel.Clock.Seek(MediaTime.FromFrames(22, new Rational(30, 1)));
            HeadlessTestHelpers.Settle();
            var window = new BrushWindow(panel);
            int steps = panel.History.UndoCount;

            turn(panel, window);

            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
            return
            [
                .. new[] { linear.StartPoint, linear.EndPoint }
                    .SelectMany(property => property.GetKeyFrameAnimation()!.KeyFrames.Cast<KeyFrame<RelativePoint>>())
                    .SelectMany(key => new[] { key.Value.Value.Point.X, key.Value.Value.Point.Y }
                        .Concat(key.Easing.Value is SplineEasing easing ? [easing.Y1, easing.Y2] : Array.Empty<float>())),
            ];
        }
    }

    [AvaloniaTest]
    public async Task The_position_of_a_stop_is_a_field_that_moves_it_past_the_others()
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var linear = WithStops(new LinearGradientBrush());
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(linear));
        Beutl.Controls.ControlConfiguration.SetConfiguration(panel.Window, TestShell.Configuration);
        var window = new BrushWindow(panel);
        int steps = panel.History.UndoCount;
        Assert.That(window.Text(Strings.GradientStop_Position), Is.EqualTo("0"));

        panel.Type(window.Field(Strings.GradientStop_Position), "50");
        Assert.Multiple(() =>
        {
            Assert.That(StopsOf(linear), Is.EqualTo(new[] { (0.25f, Colors.Lime), (0.5f, Colors.Red), (1f, Colors.Blue) }));
            Assert.That(window.Text(Strings.GradientStop_Position), Is.EqualTo("50"), "It is still the one that is edited.");
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });
        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(StopsOf(linear), Is.EqualTo(new[] { (0f, Colors.Red), (0.25f, Colors.Lime), (1f, Colors.Blue) }));

        Point middle = HeadlessTestHelpers.Center(window.Field(Strings.GradientStop_Position), panel.Window);
        Drag(panel, middle, new Vector(30, 0));
        Assert.Multiple(() =>
        {
            Assert.That(linear.GradientStops.Single(stop => stop.Color.Value == Colors.Red).Offset.Value, Is.GreaterThan(0));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1), "A drag is one step.");
            Assert.That(panel.History.IsEditing, Is.False);
        });
    }

    // A render thread that has other work sees neither the drag nor that it was taken back.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_drag_of_the_position_of_a_stop_is_taken_back_by_Escape(bool isRenderThreadBusy)
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var linear = WithStops(new LinearGradientBrush());
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(linear));
        Beutl.Controls.ControlConfiguration.SetConfiguration(panel.Window, TestShell.Configuration);
        var window = new BrushWindow(panel);
        int steps = panel.History.UndoCount;
        using var otherWork = new ManualResetEventSlim(!isRenderThreadBusy);
        RenderThread.Dispatcher.Dispatch(() => otherWork.Wait(TimeSpan.FromSeconds(30)), DispatchPriority.High);
        Point start = HeadlessTestHelpers.Center(window.Field(Strings.GradientStop_Position), panel.Window);
        panel.Window.MouseMove(start);
        panel.Window.MouseDown(start, MouseButton.Left);
        for (int i = 1; i <= 5; i++)
            panel.Window.MouseMove(start + new Vector(i * 12, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(linear.GradientStops.Single(stop => stop.Color.Value == Colors.Red).Offset.Value, Is.GreaterThan(0));

        panel.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.LeftMouseButton);
        panel.Window.MouseUp(start + new Vector(60, 0), MouseButton.Left);
        otherWork.Set();
        // The render thread evaluates the stop that the number follows.
        await HeadlessTestHelpers.WaitUntilAsync(() => window.Text(Strings.GradientStop_Position) == "0", message: "The number goes back too.");
        Assert.Multiple(() =>
        {
            Assert.That(window.IsOpen, Is.True);
            Assert.That(StopsOf(linear), Is.EqualTo(new[] { (0f, Colors.Red), (0.25f, Colors.Lime), (1f, Colors.Blue) }));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps));
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });

        // The next edit starts from where the stop is.
        panel.Type(window.Field(Strings.GradientStop_Position), "10");
        Assert.That(StopsOf(linear), Is.EqualTo(new[] { (0.1f, Colors.Red), (0.25f, Colors.Lime), (1f, Colors.Blue) }));
        Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
    }

    [AvaloniaTest]
    public async Task Another_solid_brush_has_its_fields_in_the_open_window_too()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(new SolidColorBrush(Colors.Red)));
        var window = new BrushWindow(panel);
        var next = new SolidColorBrush(Colors.Blue) { Opacity = { Value = 40 } };
        ((RectShape)panel.Object).Fill.Value = next;
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(window.Text(GraphicsStrings.Opacity), Is.EqualTo("40"));
            Assert.That(window.Picker.Color.A, Is.EqualTo(102));
            Assert.That(window.Picker.ColorMenu, Is.Not.Null);
            Assert.That(window.Picker.ColorNameContent, Is.Not.Null);
        });

        panel.Type(window.Field(GraphicsStrings.Opacity), "70");
        Assert.That(next.Opacity.Value, Is.EqualTo(70));
    }

    // Older projects have the opacity in the color, where the window sets it no longer.
    [AvaloniaTest]
    public async Task The_opacity_of_a_solid_brush_is_one_number_that_covers_that_of_its_color()
    {
        var solid = new SolidColorBrush(Color.FromArgb(128, 255, 0, 0)) { Opacity = { Value = 50 } };
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(solid));
        var window = new BrushWindow(panel);
        int steps = panel.History.UndoCount;
        Assert.Multiple(() =>
        {
            Assert.That(window.Text(GraphicsStrings.Opacity), Is.EqualTo("25.1"));
            Assert.That(window.Picker.Color.A, Is.EqualTo(64));
        });

        panel.Type(window.Field(GraphicsStrings.Opacity), "40");
        Assert.Multiple(() =>
        {
            Assert.That((solid.Opacity.Value, solid.Color.Value), Is.EqualTo((40f, Colors.Red)));
            Assert.That(window.Picker.Color.A, Is.EqualTo(102));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });
        panel.History.Undo();
        Assert.That((solid.Opacity.Value, solid.Color.Value), Is.EqualTo((50f, Color.FromArgb(128, 255, 0, 0))));

        // The slider sets the same number.
        window.DragSlider("SpectrumAlphaSlider", 1);
        Assert.Multiple(() =>
        {
            Assert.That((solid.Opacity.Value, solid.Color.Value), Is.EqualTo((100f, Colors.Red)));
            Assert.That(window.Text(GraphicsStrings.Opacity), Is.EqualTo("100"));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });

        // The color is changed without it.
        window.DragSlider("SpectrumAlphaSlider", 0);
        window.DragSlider("ThirdComponentSlider", 0.5);
        Assert.Multiple(() =>
        {
            Assert.That(solid.Opacity.Value, Is.Zero);
            Assert.That(solid.Color.Value, Is.EqualTo(Colors.Cyan));
        });
    }

    [AvaloniaTest]
    public async Task A_color_that_moves_keeps_an_opacity_of_its_own_in_its_keyframes()
    {
        var solid = new SolidColorBrush(Colors.Red);
        KeyFrameAnimation<Color> animation = Animate(solid.Color, (0, Colors.Red), (1, Color.FromArgb(128, 0, 0, 255)));
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(solid));
        var window = new BrushWindow(panel);
        panel.Clock.Seek(MediaTime.FromSeconds(1));
        await HeadlessTestHelpers.WaitUntilAsync(() => window.Picker.Color.A == 128, message: "The picker shows the color at the playhead.");
        Assert.That(window.Text(GraphicsStrings.Opacity), Is.EqualTo("100"));

        window.DragSlider("SpectrumAlphaSlider", 1);
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames.Cast<KeyFrame<Color>>().Select(key => key.Value.Value), Is.EqualTo(new[] { Colors.Red, Colors.Blue }));
            Assert.That(solid.Opacity.Value, Is.EqualTo(100));
        });
    }

    [AvaloniaTest]
    public async Task The_field_of_a_color_has_what_those_of_other_properties_with_keyframes_have()
    {
        var solid = new SolidColorBrush(Colors.Red);
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(solid));
        var window = new BrushWindow(panel);
        TextBox hex = window.Part<TextBox>("HexBox");
        Assert.That(Looks(), Is.EqualTo((false, "TextPrimaryBrush")));

        Animate(solid.Color, (0, Colors.Red), (1, Colors.Blue));
        HeadlessTestHelpers.Render(3);
        Assert.That(Looks(), Is.EqualTo((true, "AnimatedBrush")));

        Point middle = HeadlessTestHelpers.Center(hex, panel.Window);
        panel.Window.MouseMove(middle);
        panel.Window.MouseDown(middle, MouseButton.Right);
        panel.Window.MouseUp(middle, MouseButton.Right);
        HeadlessTestHelpers.Render(3);
        Assert.That(panel.Window.GetVisualDescendants().OfType<FAMenuFlyoutItem>().Where(item => item.IsEffectivelyVisible).Select(item => item.Text),
            Does.Contain(Strings.EditAnimation));

        (bool ShowsMovement, string? Color) Looks() => (
            hex.GetVisualDescendants().OfType<MovementButton>().Single().IsEffectivelyVisible,
            new[] { "TextPrimaryBrush", "AnimatedBrush" }.FirstOrDefault(key => Equals(hex.FindResource(hex.ActualThemeVariant, key), hex.Foreground)));
    }

    [AvaloniaTest]
    public async Task The_opacity_of_a_solid_brush_has_keyframes_like_other_numbers()
    {
        var solid = new SolidColorBrush(Colors.Red);
        KeyFrameAnimation<float> animation = Animate(solid.Opacity, (0, 0), (1, 100));
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(solid));
        var window = new BrushWindow(panel);
        panel.Clock.Seek(MediaTime.FromSeconds(1));
        await HeadlessTestHelpers.WaitUntilAsync(() => window.Text(GraphicsStrings.Opacity) == "100");

        window.DragSlider("SpectrumAlphaSlider", 0);
        Assert.That(Values(animation), Is.EqualTo(new[] { 0, 0 }));

        panel.Type(window.Field(GraphicsStrings.Opacity), "60");
        Assert.Multiple(() =>
        {
            Assert.That(Values(animation), Is.EqualTo(new[] { 0, 60 }));
            Assert.That(solid.Opacity.Value, Is.EqualTo(100));
        });
    }

    // The keyframes of the brush's opacity count on top of that of the color, so that is not lost when they come or go.
    [AvaloniaTest]
    public async Task A_solid_brush_stays_as_opaque_as_it_is_when_its_opacity_gets_or_loses_keyframes()
    {
        var solid = new SolidColorBrush(Color.FromArgb(51, 255, 0, 0)) { Opacity = { Value = 50 } };
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(solid));
        var window = new BrushWindow(panel);
        Opacity().StartAnimation(MediaTime.Zero);
        Assert.That(Shown(), Is.EqualTo((true, 10)));
        Opacity().RemoveAnimation();
        Assert.That(Shown(), Is.EqualTo((false, 10)));
        panel.History.Undo();
        panel.History.Undo();
        Assert.That((solid.Opacity.Value, solid.Color.Value.A), Is.EqualTo((50, 51)));

        Animate(solid.Opacity, (0, 20), (1, 40));
        HeadlessTestHelpers.Render(3);
        Opacity().EndAnimation();
        Assert.That(Shown(), Is.EqualTo((false, 8)), "It stays as at the last keyframe.");

        PropertyEditorViewModel Opacity() => (PropertyEditorViewModel)window.Field(GraphicsStrings.Opacity).DataContext!;

        // Whether it has keyframes, and how much of it shows at the start.
        (bool Moves, int Percent) Shown() => (
            solid.Opacity.GetPropertyAnimation() is not null,
            (int)Math.Round(solid.Opacity.Evaluate(new EvaluationContext(MediaTime.Zero)) * solid.Color.Value.A / 255));
    }

    [AvaloniaTest]
    public async Task The_details_are_on_a_page_behind_which_Escape_leaves_first()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(WithStops(new LinearGradientBrush())));
        var window = new BrushWindow(panel);
        string[] front = window.FieldNames();
        window.Click("DetailsButton");
        string[] behind = window.FieldNames();
        Assert.Multiple(() =>
        {
            Assert.That(front, Does.Contain(GraphicsStrings.Angle).And.Contain(GraphicsStrings.Opacity));
            Assert.That(behind, Does.Contain(GraphicsStrings.LinearGradientBrush_StartPoint).And.Contain(GraphicsStrings.GradientBrush_SpreadMethod));
            Assert.That(behind, Has.None.AnyOf(front.Cast<object>().ToArray()));
        });

        panel.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);
        Assert.That(window.IsOpen, Is.True);
        Assert.That(window.FieldNames(), Is.EqualTo(front));

        panel.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);
        Assert.That(window.IsOpen, Is.False);
    }

    [AvaloniaTest]
    public async Task The_window_closes_with_the_panel_of_its_element()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(WithStops(new LinearGradientBrush())));
        var window = new BrushWindow(panel);
        PropertyEditorViewModel angle = (PropertyEditorViewModel)window.Field(GraphicsStrings.Angle).DataContext!;

        panel.Tab.Element.Value = null;
        HeadlessTestHelpers.Render(4);
        Assert.Multiple(() =>
        {
            Assert.That(window.IsOpen, Is.False);
            Assert.That(angle.IsDisposed, Is.True, "Nothing follows the brush any more.");
        });
    }

    [AvaloniaTest]
    public async Task A_file_chosen_in_the_window_is_what_the_brush_draws()
    {
        var brush = new DrawableBrush();
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(brush));
        string picture = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(picture, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        var file = new Mock<IStorageFile>();
        file.SetupGet(item => item.Path).Returns(new Uri(picture));
        var storage = new Mock<IStorageProvider>();
        storage.Setup(provider => provider.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>())).ReturnsAsync([file.Object]);
        TestStorageProviderFactory.SetProvider(panel.Window, storage.Object);
        try
        {
            var window = new BrushWindow(panel);
            int steps = panel.History.UndoCount;
            window.Click("chooseFileButton");
            Assert.Multiple(() =>
            {
                Assert.That((brush.Drawable.Value as SourceImage)?.Source.Value?.Uri.LocalPath, Is.EqualTo(picture));
                Assert.That(window.Part<DropDownButton>("drawableButton").Content, Is.EqualTo(Path.GetFileNameWithoutExtension(picture)));
                Assert.That(window.Part<Button>("editButton").IsEffectivelyVisible, Is.True);
                Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
            });

            panel.History.Undo();
            HeadlessTestHelpers.Render(3);
            Assert.That(brush.Drawable.Value, Is.Null);
            Assert.That(window.Part<Button>("chooseFileButton").IsEffectivelyVisible, Is.True);
        }
        finally
        {
            File.Delete(picture);
        }
    }

    // Also once the editor that opened the tab is gone, as when another element is selected.
    [AvaloniaTest]
    public async Task What_a_brush_draws_is_edited_in_a_tab_with_the_fields_of_an_element()
    {
        var ellipse = new EllipseShape();
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(new DrawableBrush { Drawable = { Value = ellipse } }));
        new BrushWindow(panel).Click("editButton");
        ObjectPropertyTabViewModel tab = panel.EditorContext.FindToolTab<ObjectPropertyTabViewModel>()!;
        ObjectFieldsViewModel fields = tab.ChildContext.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(fields.Target, Is.SameAs(ellipse));
            Assert.That(tab.Title.Value, Is.EqualTo(GraphicsStrings.EllipseShape));
            Assert.That(fields.Sections.Select(section => section.Title), Is.EqualTo(panel.Sections.Select(section => section.Title)));
            Assert.That(fields.Contexts.OfType<IServiceProvider>().Select(PropertiesEditorViewModel.SurfaceOf), Is.All.EqualTo(PropertyEditorSurface.Field));
        });

        panel.Tab.Element.Value = null;
        var view = new ObjectPropertyTabView { DataContext = tab };
        panel.Window.Content = view;
        HeadlessTestHelpers.Render(4);
        int steps = panel.History.UndoCount;
        IPropertyEditorContext x = fields.Sections.OfType<PlacementSectionViewModel>().Single().Fields[0];
        panel.Type(view.GetVisualDescendants().OfType<PropertyEditor>().First(field => ReferenceEquals((field.DataContext as PropertyEditorViewModel)?.PartOf, x)), "40");
        Assert.Multiple(() =>
        {
            Assert.That(((TransformGroup)ellipse.Transform.Value!).Children.OfType<TranslateTransform>().Single().X.Value, Is.EqualTo(40));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });

        panel.History.Undo();
        Assert.That(ellipse.Transform.Value, Is.Null.Or.InstanceOf<TransformGroup>().With.Property(nameof(TransformGroup.Children)).Empty);
    }

    // A photo covers its place, and of a shape nothing is cut off, also once one takes the place of the other.
    [AvaloniaTest]
    public async Task The_picture_fits_what_the_brush_draws()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(new DrawableBrush { Drawable = { Value = new SourceImage() } }));
        var window = new BrushWindow(panel);
        Assert.That(window.Part<Avalonia.Controls.Image>("picture").Stretch, Is.EqualTo(Avalonia.Media.Stretch.UniformToFill));

        ((BrushEditorViewModel)panel.Editor(((RectShape)panel.Object).Fill)).ChangeDrawableType(typeof(EllipseShape));
        HeadlessTestHelpers.Render(3);
        Assert.That(window.Part<Avalonia.Controls.Image>("picture").Stretch, Is.EqualTo(Avalonia.Media.Stretch.Uniform));
    }

    [AvaloniaTest]
    public async Task The_picture_of_a_noise_goes_with_its_brush()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => Filled(new PerlinNoiseBrush { BaseFrequencyX = { Value = 2 }, BaseFrequencyY = { Value = 2 } }));
        var editor = (BrushEditorViewModel)panel.Editor(((RectShape)panel.Object).Fill);
        var picture = (Avalonia.Media.ImageBrush)editor.AvaloniaBrush.Value!;
        await HeadlessTestHelpers.WaitUntilAsync(() => picture.Source is not null);

        ((RectShape)panel.Object).Fill.Value = null;
        HeadlessTestHelpers.Render(3);
        Assert.That(picture.Source, Is.Null, "Its memory is given back at once.");
    }

    [AvaloniaTest]
    public async Task A_brush_can_refer_to_another_which_its_field_then_shows()
    {
        var red = new SolidColorBrush(Colors.Red);
        var shape = Filled(WithStops(new LinearGradientBrush()));
        shape.Pen.Value = new Pen { Brush = { Value = red } };
        using Panel_ panel = await Panel_.OpenAsync(() => shape);
        var window = new BrushWindow(panel);
        window.Click("MenuButton");
        FAMenuFlyoutItem refer = panel.Window.GetVisualDescendants().OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.Brush_ReferToAnother);
        HeadlessTestHelpers.Click(refer);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(shape.Fill.Value, Is.TypeOf<BrushPresenter>());
            Assert.That(window.Part<TabStrip>("KindTabs").SelectedIndex, Is.EqualTo(-1));
            Assert.That(window.Part<DropDownButton>("referenceButton").Content, Is.EqualTo(StatusStrings.None));
        });

        var editor = (BrushEditorViewModel)panel.Editor(shape.Fill);
        editor.SetTarget(red);
        RenderThreadDrain.DrainEvaluations();
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(window.Part<DropDownButton>("referenceButton").Content, Is.EqualTo(CoreObjectHelper.GetDisplayName(red)));
            Assert.That((editor.SwatchBrush.Value as Avalonia.Media.SolidColorBrush)?.Color, Is.EqualTo(Avalonia.Media.Colors.Red));
        });
    }

    // Each by itself: two gradients of different angles are both turned by 90 degrees.
    [AvaloniaTest]
    public async Task What_the_window_changes_reaches_every_selected_element()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => Filled(WithStops(new LinearGradientBrush { StartPoint = { Value = At(0, 0.5f) }, EndPoint = { Value = At(1, 0.5f) } })),
            () => Filled(WithStops(new LinearGradientBrush { StartPoint = { Value = At(0.5f, 0) }, EndPoint = { Value = At(0.5f, 1) } })));
        LinearGradientBrush[] brushes = [.. panel.Elements.Select(element => (LinearGradientBrush)((RectShape)element.Objects[0]).Fill.Value!)];
        var window = new BrushWindow(panel);
        int steps = panel.History.UndoCount;

        window.Click("RotateButton");
        Assert.Multiple(() =>
        {
            Assert.That(brushes.Select(brush => (brush.StartPoint.Value, brush.EndPoint.Value)), Is.EqualTo(new[]
            {
                (At(0.5f, 0), At(0.5f, 1)), (At(1, 0.5f), At(0, 0.5f)),
            }));
            Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 1));
        });

        window.Click("FlipButton");
        Assert.That(brushes.Select(brush => brush.GradientStops[0].Color.Value), Is.All.EqualTo(Colors.Blue));

        panel.Type(window.Field(GraphicsStrings.Angle), "0");
        Assert.That(brushes.Select(brush => (brush.StartPoint.Value, brush.EndPoint.Value)), Is.All.EqualTo((At(0, 0.5f), At(1, 0.5f))));

        panel.Type(window.Field(GraphicsStrings.Opacity), "30");
        Assert.That(brushes.Select(brush => brush.Opacity.Value), Is.All.EqualTo(30));
        Assert.That(panel.History.UndoCount, Is.EqualTo(steps + 4));
    }

    [AvaloniaTest]
    public async Task The_opacity_of_several_solid_brushes_covers_that_of_the_color_of_each()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => Filled(new SolidColorBrush(Color.FromArgb(128, 255, 0, 0))),
            () => Filled(new SolidColorBrush(Color.FromArgb(64, 0, 0, 255))));
        SolidColorBrush[] brushes = [.. panel.Elements.Select(element => (SolidColorBrush)((RectShape)element.Objects[0]).Fill.Value!)];

        panel.Type(new BrushWindow(panel).Field(GraphicsStrings.Opacity), "80");

        Assert.That(brushes.Select(brush => (brush.Opacity.Value, brush.Color.Value)), Is.EqualTo(new[] { (80f, Colors.Red), (80f, Colors.Blue) }));
    }

    [Test]
    public void Every_choice_in_the_window_has_a_name()
    {
        Type[] choices =
        [
            typeof(GradientSpreadMethod), typeof(Stretch), typeof(TileMode), typeof(BitmapInterpolationMode), typeof(PerlinNoiseType),
        ];
        Assert.That(
            choices.SelectMany(type => type.GetFields().Where(field => field.IsStatic))
                .Where(field => field.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.DisplayAttribute), false) is not
                    [System.ComponentModel.DataAnnotations.DisplayAttribute display] || string.IsNullOrEmpty(display.GetName()))
                .Select(field => $"{field.DeclaringType!.Name}.{field.Name}"),
            Is.Empty);
    }

    private static RelativePoint At(float x, float y) => new(x, y, RelativeUnit.Relative);

    private static RectShape Filled(Brush? brush)
        => new() { Width = { Value = 200 }, Height = { Value = 100 }, Fill = { Value = brush } };

    private static T WithStops<T>(T brush)
        where T : GradientBrush
    {
        brush.GradientStops.Replace([new(Colors.Red, 0), new(Colors.Lime, 0.25f), new(Colors.Blue, 1)]);
        return brush;
    }

    private static IEnumerable<(float, Color)> StopsOf(Brush? brush)
        => ((GradientBrush)brush!).GradientStops.Select(stop => (stop.Offset.Value, stop.Color.Value));

    // Opened by a click on the field of the fill.
    private sealed class BrushWindow
    {
        private readonly Panel_ _panel;

        public BrushWindow(Panel_ panel)
        {
            _panel = panel;
            panel.Window.Width = 1200;
            panel.View.Width = 400;
            panel.View.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
            HeadlessTestHelpers.Render(3);
            HeadlessTestHelpers.Click(panel.View.GetVisualDescendants().OfType<BrushEditor>().First(editor => editor.IsEffectivelyVisible)
                .FindControl<Button>("fieldButton")!);
            HeadlessTestHelpers.Render(4);
        }

        public bool IsOpen => _panel.Window.GetVisualDescendants().OfType<BrushEditorFlyoutPresenter>().Any();

        public BrushEditorFlyoutPresenter Presenter => _panel.Window.GetVisualDescendants().OfType<BrushEditorFlyoutPresenter>().Single();

        public SimpleColorPicker Picker => (SimpleColorPicker)Presenter.Content!;

        public T Part<T>(string name)
            where T : Control
            => Presenter.GetVisualDescendants().OfType<T>().Single(part => part.Name == name);

        public void Click(string button)
        {
            HeadlessTestHelpers.Click(Part<Button>(button));
            HeadlessTestHelpers.Render(3);
        }

        public void Choose(string tabs, int index)
        {
            HeadlessTestHelpers.Click(Part<TabStrip>(tabs).ContainerFromIndex(index)!);
            HeadlessTestHelpers.Render(3);
        }

        // Of those that show, without the name of a unit.
        public string[] FieldNames() => [.. Fields().Select(field => field.Header).OfType<string>()];

        public PropertyEditor Field(string name) => Fields().Single(field => field.Header == name);

        public string? Text(string name) => Field(name).GetVisualDescendants().OfType<TextBox>().First().Text;

        // Drags the thumb to a place of the slider, from 0 to 1.
        public void DragSlider(string name, double to)
        {
            // The window shows a change, such as one that was undone, once the render thread has evaluated the brush.
            RenderThreadDrain.DrainEvaluations();
            ColorSlider slider = Part<ColorSlider>(name);
            Point start = HeadlessTestHelpers.Center(slider.GetVisualDescendants().OfType<Thumb>().Single(), _panel.Window);
            Point end = slider.TranslatePoint(new Point(10 + (to * (slider.Bounds.Width - 20)), slider.Bounds.Height / 2), _panel.Window)!.Value;
            Drag(_panel, start, end - start);
            HeadlessTestHelpers.Render(3);
        }

        private IEnumerable<PropertyEditor> Fields()
            => Presenter.GetVisualDescendants().OfType<PropertyEditor>().Where(field => field.IsEffectivelyVisible);
    }
}
