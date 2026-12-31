using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Media;
using Moq;
using Reactive.Bindings;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using AvaColors = Avalonia.Media.Colors;
using ColorSpectrum = Avalonia.Controls.Primitives.ColorSpectrum;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class ColorPickerDragTests
{
    public enum DragEnd { CaptureLoss, Playback, Escape, Undo }

    [AvaloniaTest]
    public void The_grading_picker_previews_a_component_wheel_drag_and_confirms_it_on_release()
    {
        var initial = new GradingColor(0.2f, 0.3f, 0.4f);
        var picker = new GradingColorPicker { Color = initial };
        using var host = new ControlHost(picker, 360, 650);
        picker.ShowDetails = true;
        HeadlessTestHelpers.Render(3);

        (GradingColor, GradingColor)? changed = null;
        List<(GradingColor, GradingColor)> confirmed = [];
        picker.ColorChanged += (_, e) => changed = e;
        picker.ColorConfirmed += (_, e) => confirmed.Add(e);
        GradingWheel red = picker.GetVisualDescendants().OfType<GradingWheel>().Single(w => w.Name == "FirstComponentWheel");
        Point start = red.TranslatePoint(new Point(red.Bounds.Width / 2, red.Bounds.Height / 2), host.Window)!.Value;
        Point end = start + new Vector(30, 0);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);

        GradingColor preview = picker.Color;
        Assert.That(preview.R, Is.GreaterThan(initial.R));
        Assert.That((preview.G, preview.B), Is.EqualTo((initial.G, initial.B)));
        Assert.That(changed, Is.EqualTo((initial, preview)));
        Assert.That(confirmed, Is.Empty);
        host.Window.MouseUp(end, MouseButton.Left);
        Assert.That(confirmed, Is.EqualTo(new[] { (initial, preview) }));
    }

    [AvaloniaTest]
    [TestCase(GradingColorPickerInputType.Rgb)]
    [TestCase(GradingColorPickerInputType.Hsv)]
    public void The_grading_picker_still_previews_and_confirms_values_entered_in_its_boxes(GradingColorPickerInputType inputType)
    {
        var initial = new GradingColor(0.8f, 0, 0);
        var expected = new GradingColor(1.1f, 0, 0);
        var picker = new GradingColorPicker { Color = initial, InputType = inputType, ShowDetails = true };
        var focusTarget = new Border { Focusable = true, Child = picker };
        using var host = new ControlHost(focusTarget, 360, 650);
        List<(GradingColor, GradingColor)> confirmed = [];
        picker.ColorConfirmed += (_, e) => confirmed.Add(e);
        var components = picker.GetVisualDescendants().OfType<GradingColorComponentsEditor>().Single();
        TextBox box = components.GetVisualDescendants().OfType<TextBox>().ElementAt(inputType == GradingColorPickerInputType.Rgb ? 0 : 2);

        box.Focus();
        box.SelectAll();
        host.Window.KeyTextInput("110");
        HeadlessTestHelpers.Render();
        Assert.That(picker.Color, Is.EqualTo(expected));
        Assert.That(confirmed, Is.Empty);

        focusTarget.Focus();
        Assert.That(confirmed, Is.EqualTo(new[] { (initial, expected) }));
    }

    // Avalonia's spectrum maps points to colors only once it has built its color map in the background.
    private static Task WaitForColorMapAsync(ColorSpectrum spectrum)
    {
        FieldInfo map = typeof(ColorSpectrum).GetField("_hsvValues", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new AssertionException("ColorSpectrum no longer keeps its color map in _hsvValues.");
        return HeadlessTestHelpers.WaitUntilAsync(() => ((ICollection)map.GetValue(spectrum)!).Count > 0);
    }

    // Avalonia's spectrum keeps its pressed state after losing the capture; the picker must not let hovering recolor it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_spectrum_press_that_lost_capture_or_was_stopped_ignores_hovering(bool stop)
    {
        var picker = new SimpleColorPicker { Color = AvaColors.Red };
        int confirmed = 0;
        picker.ColorConfirmed += (_, _) => confirmed++;
        var window = new Window { Content = picker, Width = 400, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            picker.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .Single(button => button.Name == "ToggleSpectrumShapeButton").IsChecked = true;
            HeadlessTestHelpers.Render(3);
            ColorSpectrum spectrum = picker.GetVisualDescendants().OfType<ColorSpectrum>().First(s => s.IsEffectivelyVisible);
            await WaitForColorMapAsync(spectrum);
            IPointer? pointer = null;
            spectrum.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
                RoutingStrategies.Tunnel, handledEventsToo: true);
            Point At(double x, double y) => spectrum.TranslatePoint(
                new Point(x * spectrum.Bounds.Width, y * spectrum.Bounds.Height), window)!.Value;

            window.MouseMove(At(0.3, 0.3));
            window.MouseDown(At(0.3, 0.3), MouseButton.Left);
            window.MouseMove(At(0.6, 0.6), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            Assert.That(picker.IsDragging, Is.True);
            Color2 reached = picker.Color;

            if (stop)
                picker.StopDrag();
            else
                pointer!.Capture(null);

            window.MouseMove(At(0.8, 0.2));
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(picker.IsDragging, Is.False);
                Assert.That(picker.Color, Is.EqualTo(reached));
                Assert.That(confirmed, Is.EqualTo(stop ? 0 : 1), "Capture loss confirms as release does; StopDrag does not.");
            });

            window.MouseUp(At(0.8, 0.2), MouseButton.Left);
            // The next press drags again.
            window.MouseMove(At(0.2, 0.8));
            window.MouseDown(At(0.2, 0.8), MouseButton.Left);
            window.MouseMove(At(0.4, 0.7), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(0.4, 0.7), MouseButton.Left);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(picker.Color, Is.Not.EqualTo(reached));
                Assert.That(confirmed, Is.EqualTo(stop ? 1 : 2));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void The_plane_of_the_brush_window_takes_presses_up_to_its_edges_and_the_arrow_keys()
    {
        var plane = new ColorPlane { HsvColor = new Avalonia.Media.HsvColor(1, 120, 0.5, 0.5) };
        using var host = new ControlHost(plane, 200, 100);
        int changes = 0;
        plane.ColorChanged += (_, _) => changes++;
        plane.Focus();
        host.Window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        host.Window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Shift);
        Assert.That((Math.Round(plane.HsvColor.S, 3), Math.Round(plane.HsvColor.V, 3), plane.HsvColor.H, changes), Is.EqualTo((0.51, 0.6, 120, 2)));

        host.Window.MouseDown(new Point(100, 50), MouseButton.Left);
        host.Window.MouseMove(new Point(500, -40), RawInputModifiers.LeftMouseButton);
        Assert.That((plane.HsvColor.S, plane.HsvColor.V), Is.EqualTo((1d, 1d)));
        host.Window.MouseUp(new Point(500, -40), MouseButton.Left);
        host.Window.MouseMove(new Point(20, 20));
        Assert.That((plane.HsvColor.S, plane.HsvColor.V, plane.HsvColor.H), Is.EqualTo((1d, 1d, 120d)));
    }

    [AvaloniaTest]
    [TestCase(DragEnd.CaptureLoss)]
    [TestCase(DragEnd.Playback)]
    [TestCase(DragEnd.Escape)]
    [TestCase(DragEnd.Undo)]
    public async Task A_solid_color_drag_in_the_brush_flyout_keeps_on_capture_loss_and_playback_and_reverts_on_Escape_and_Undo(
        DragEnd end)
    {
        var brush = new SolidColorBrush(Colors.Red);
        var shape = new RectShape { Fill = { Value = brush } };
        using var history = new HistoryScope(shape);
        var playing = new ReactivePropertySlim<bool>(false);
        var player = new Mock<IPreviewPlayer>();
        player.SetupGet(x => x.IsPlaying).Returns(playing);
        using var viewModel = new BrushEditorViewModel(
            new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)shape.Fill, shape));
        viewModel.Accept(new ServiceVisitor((typeof(HistoryManager), history.History), (typeof(IPreviewPlayer), player.Object)));
        var editor = new BrushEditor { DataContext = viewModel };
        var window = new Window { Content = editor, Width = 480, Height = 700 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            editor.BrushPreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(3);
            ColorPlane plane = window.GetVisualDescendants().OfType<ColorPlane>().Single();
            IPointer? pointer = null;
            plane.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
                RoutingStrategies.Tunnel, handledEventsToo: true);
            Point At(double x, double y) => plane.TranslatePoint(
                new Point(x * plane.Bounds.Width, y * plane.Bounds.Height), window)!.Value;

            window.MouseMove(At(0.3, 0.3));
            window.MouseDown(At(0.3, 0.3), MouseButton.Left);
            window.MouseMove(At(0.6, 0.6), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            Color reached = brush.Color.Value;
            Assert.That(reached, Is.Not.EqualTo(Colors.Red));
            Assert.That(history.History.IsEditing, Is.True, "The drag must hold an edit session.");

            switch (end)
            {
                case DragEnd.CaptureLoss:
                    pointer!.Capture(null);
                    break;
                case DragEnd.Playback:
                    playing.Value = true;
                    playing.Value = false;
                    break;
                case DragEnd.Escape:
                    window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                    window.KeyRelease(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                    break;
                case DragEnd.Undo:
                    Assert.That(history.History.TryCancelGesture(), Is.True);
                    break;
            }

            HeadlessTestHelpers.Render();
            Assert.That(history.History.IsEditing, Is.False, "The end closes the session before any release.");
            // Neither a further move nor the release recolors the brush.
            window.MouseMove(At(0.8, 0.2), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(0.8, 0.2), MouseButton.Left);
            HeadlessTestHelpers.Render();

            bool kept = end is DragEnd.CaptureLoss or DragEnd.Playback;
            SimpleColorPicker picker = window.GetVisualDescendants().OfType<SimpleColorPicker>().Single();
            Color Shown() => Color.FromArgb(picker.Color.A, picker.Color.R, picker.Color.G, picker.Color.B);
            // A reverted color reaches the picker through the render thread, which Render does not wait for.
            await HeadlessTestHelpers.WaitUntilAsync(() => Shown() == brush.Color.Value, message: "The picker shows the brush's color.");
            Assert.Multiple(() =>
            {
                Assert.That(brush.Color.Value, Is.EqualTo(kept ? reached : Colors.Red));
                Assert.That(history.History.UndoCount, Is.EqualTo(kept ? 1 : 0));
                Assert.That(history.History.IsEditing, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_brush_picker_shows_the_color_between_keys_and_adds_one_there(bool separated)
    {
        var brush = new SolidColorBrush(Colors.Red);
        var animation = new KeyFrameAnimation<Color>();
        animation.KeyFrames.Add(new KeyFrame<Color> { Value = { Value = Colors.Blue } });
        animation.KeyFrames.Add(new KeyFrame<Color> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = Colors.Lime } });
        brush.Color.SetKeyFrameAnimation(animation);
        if (separated) ComponentAnimations.Separate(brush.Color);
        var shape = new RectShape { Fill = { Value = brush } };
        using var history = new HistoryScope(shape);
        var time = new ReactivePropertySlim<MediaTime>(MediaTime.FromSeconds(0.5));
        var clock = new Mock<IEditorClock>();
        clock.SetupGet(x => x.CurrentTime).Returns(time);
        using var viewModel = new BrushEditorViewModel(
            new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)shape.Fill, shape));
        viewModel.Accept(new ServiceVisitor((typeof(HistoryManager), history.History), (typeof(IEditorClock), clock.Object)));
        Color At(double seconds) => brush.Color.Evaluate(new EvaluationContext(MediaTime.FromSeconds(seconds)));
        Color between = At(0.5);
        await HeadlessTestHelpers.WaitUntilAsync(() => Picked() == between);

        // The playhead moves before the color is confirmed.
        viewModel.WriteColor(Colors.Black);
        time.Value = MediaTime.FromSeconds(0.8);
        viewModel.SetColor(between, Colors.White);
        Assert.Multiple(() =>
        {
            Assert.That(At(0), Is.EqualTo(Colors.Blue));
            Assert.That(At(0.5), Is.EqualTo(Colors.White));
            Assert.That(At(1), Is.EqualTo(Colors.Lime));
            Assert.That(brush.Color.Value, Is.EqualTo(Colors.Red));
            Assert.That(history.History.UndoCount, Is.EqualTo(1));
        });
        await HeadlessTestHelpers.WaitUntilAsync(() => Picked() == At(0.8), message: "The picker follows the playhead again.");

        Assert.That(history.History.Undo(), Is.True);
        Assert.That(At(0.5), Is.EqualTo(between));

        // A color put back to what it was leaves nothing behind.
        between = At(0.8);
        viewModel.WriteColor(Colors.Black);
        viewModel.SetColor(between, between);
        Assert.That(history.History.UndoCount, Is.Zero);
        Assert.That(history.History.HasPendingOperations, Is.False);

        Color? Picked() => (viewModel.PickerBrush.Value as Avalonia.Media.SolidColorBrush)?.Color.ToBtlColor();
    }

    // The flyout's picker follows the color shown at the playhead, which must not become the brush's own color.
    [AvaloniaTest]
    public async Task Seeking_with_the_brush_flyout_open_leaves_an_animated_color_unchanged()
    {
        var brush = new SolidColorBrush(Colors.Red);
        var animation = new KeyFrameAnimation<Color>();
        animation.KeyFrames.Add(new KeyFrame<Color> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = Colors.Blue } });
        animation.KeyFrames.Add(new KeyFrame<Color> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = Colors.Lime } });
        brush.Color.SetKeyFrameAnimation(animation);
        var shape = new RectShape { Fill = { Value = brush } };
        using var history = new HistoryScope(shape);
        var time = new ReactivePropertySlim<MediaTime>(MediaTime.Zero);
        var clock = new Mock<IEditorClock>();
        clock.SetupGet(x => x.CurrentTime).Returns(time);
        using var viewModel = new BrushEditorViewModel(
            new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)shape.Fill, shape));
        viewModel.Accept(new ServiceVisitor((typeof(HistoryManager), history.History), (typeof(IEditorClock), clock.Object)));
        var editor = new BrushEditor { DataContext = viewModel };
        var window = new Window { Content = editor, Width = 480, Height = 700 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            editor.BrushPreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(3);
            SimpleColorPicker picker = window.GetVisualDescendants().OfType<SimpleColorPicker>().Single();
            Color Shown() => Color.FromArgb(picker.Color.A, picker.Color.R, picker.Color.G, picker.Color.B);
            await HeadlessTestHelpers.WaitUntilAsync(() => Shown() == Colors.Blue, message: "The picker shows the color at 0s.");

            time.Value = MediaTime.FromSeconds(1);
            await HeadlessTestHelpers.WaitUntilAsync(() => Shown() == Colors.Lime, message: "The picker follows the seek.");
            HeadlessTestHelpers.Render(3);

            history.History.Commit();
            Assert.Multiple(() =>
            {
                Assert.That(brush.Color.Value, Is.EqualTo(Colors.Red));
                Assert.That(history.History.UndoCount, Is.EqualTo(0), "Following the playhead records nothing.");
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(DragEnd.CaptureLoss)]
    [TestCase(DragEnd.Playback)]
    [TestCase(DragEnd.Escape)]
    [TestCase(DragEnd.Undo)]
    public void A_grading_wheel_drag_keeps_on_capture_loss_and_playback_and_reverts_on_Escape_and_Undo(DragEnd end)
    {
        var effect = new ColorGrading();
        using var history = new HistoryScope(effect);
        var playing = new ReactivePropertySlim<bool>(false);
        var player = new Mock<IPreviewPlayer>();
        player.SetupGet(x => x.IsPlaying).Returns(playing);
        using var viewModel = new GradingColorEditorViewModel(
            new AnimatablePropertyAdapter<GradingColor>((AnimatableProperty<GradingColor>)effect.Shadows, effect));
        viewModel.Accept(new ServiceVisitor((typeof(HistoryManager), history.History), (typeof(IPreviewPlayer), player.Object)));
        var wheel = new ColorGradingWheel();
        viewModel.Accept(wheel);
        var window = new Window { Content = wheel, Width = 300, Height = 500 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            GradingWheel thumb = wheel.GetVisualDescendants().OfType<GradingWheel>().First(w => w.IsEffectivelyVisible);
            IPointer? pointer = null;
            thumb.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
                RoutingStrategies.Tunnel, handledEventsToo: true);
            Point start = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start + new Vector(40, 0), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            GradingColor reached = effect.Shadows.Value;
            Assert.That(reached, Is.Not.EqualTo(GradingColor.Zero));
            Assert.That(history.History.IsEditing, Is.True, "The drag must hold an edit session.");

            switch (end)
            {
                case DragEnd.CaptureLoss:
                    pointer!.Capture(null);
                    break;
                case DragEnd.Playback:
                    playing.Value = true;
                    playing.Value = false;
                    break;
                case DragEnd.Escape:
                    window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                    window.KeyRelease(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                    break;
                case DragEnd.Undo:
                    Assert.That(history.History.TryCancelGesture(), Is.True);
                    break;
            }

            HeadlessTestHelpers.Render();
            Assert.That(history.History.IsEditing, Is.False, "The end closes the session before any release.");
            window.MouseMove(start + new Vector(80, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(start + new Vector(80, 0), MouseButton.Left);
            HeadlessTestHelpers.Render();

            bool kept = end is DragEnd.CaptureLoss or DragEnd.Playback;
            Assert.Multiple(() =>
            {
                Assert.That(effect.Shadows.Value, Is.EqualTo(kept ? reached : GradingColor.Zero));
                Assert.That(history.History.UndoCount, Is.EqualTo(kept ? 1 : 0));
                Assert.That(history.History.IsEditing, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }
}
