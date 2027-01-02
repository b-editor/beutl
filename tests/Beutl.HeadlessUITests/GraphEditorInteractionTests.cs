using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Configuration;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using GraphScope = Beutl.HeadlessUITests.GraphEditorContextMenuTests.GraphScope;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class GraphEditorInteractionTests
{
    [AvaloniaTest]
    [TestCase("key")]
    [TestCase("box")]
    [TestCase("tangent")]
    [TestCase("range")]
    public async Task SmartMagnify_preserves_the_drag_result(string drag)
    {
        var plain = await Drag(false);
        Assert.That(await Drag(true), Is.EqualTo(plain), drag);

        async Task<object> Drag(bool magnify)
        {
            using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: drag == "box");
            var model = graph.Model;
            model.ShowTransformBox.Value = drag == "box";
            if (drag == "tangent") model.SelectedView.Value!.SetSelection([graph.Second]);
            HeadlessTestHelpers.Render();
            Point first = graph.Position(graph.First), second = graph.Position(graph.Second);
            Point start = drag switch
            {
                "key" => first,
                "box" => new Point(second.X, first.Y),
                "tangent" => graph.Handle("ControlPoint2").TranslatePoint(default, graph.Window)!.Value,
                "range" => second + new Vector(-12, 12),
                _ => throw new ArgumentOutOfRangeException(nameof(drag))
            };
            var modifiers = drag == "range" ? GraphScope.CommandModifier : RawInputModifiers.None;
            var panel = graph.View.FindControl<Panel>("graphPanel")!;
            graph.HitTest(start);
            graph.Window.MouseMove(start, modifiers);
            graph.Window.MouseDown(start, MouseButton.Left, modifiers);
            Point middle = start + new Vector(16, -15);
            graph.Window.MouseMove(middle, modifiers | RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            if (magnify)
                SmartMagnify.Raise(panel, graph.Window.TranslatePoint(middle, panel)!.Value);

            // The next move uses the current scale together with the original press position.
            Point end = middle + new Vector(1, 0);
            graph.Window.MouseMove(end, modifiers | RawInputModifiers.LeftMouseButton);
            graph.Window.MouseUp(end, MouseButton.Left, modifiers);
            HeadlessTestHelpers.Render();
            if (magnify && drag == "key")
                HeadlessCapture.SaveIfRequested(graph.View, nameof(GraphEditorInteractionTests), "smart-drag");

            var curve = (SplineEasing)graph.Second.Easing.Value;
            bool selected = Selected(graph).Contains(graph.Second);
            if (!magnify)
            {
                Assert.That(drag switch
                {
                    "key" => graph.First.Value.Value != 100,
                    "box" => graph.Second.KeyTime.Value != MediaTime.FromSeconds(1.5),
                    "tangent" => curve.X2 != 0.75f,
                    _ => selected
                }, Is.True, $"The {drag} drag did not take effect.");
            }
            return new
            {
                First = (graph.First.KeyTime.Value, graph.First.Value.Value),
                Second = (graph.Second.KeyTime.Value, graph.Second.Value.Value),
                curve.X2,
                curve.Y2,
                Selection = (Selected(graph).Contains(graph.First), selected),
                Scale = (model.Options.Value.Scale, model.ScaleY.Value),
                Offset = model.ScrollOffset.Value
            };
        }
    }

    [AvaloniaTest]
    [TestCase("RulerBar")]
    [TestCase("graphPanel")]
    [TestCase("verticalScale")]
    public async Task SmartMagnify_fits_both_axes(string surface)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        graph.View.Focus();
        graph.FitAll();
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        var model = graph.Model;
        var fitted = (model.Options.Value.Scale, model.ScaleY.Value, scroll.Offset);
        model.Options.Value = model.Options.Value with { Scale = fitted.Scale * 2 };
        model.ScaleY.Value *= 2;
        HeadlessTestHelpers.Render();
        for (int i = 0; i < 2; i++)
        {
            SmartMagnify.Raise(graph.View.FindControl<Control>(surface)!);
            if (surface == "graphPanel" && i == 0)
                HeadlessCapture.SaveIfRequested(graph.View, nameof(GraphEditorInteractionTests), "smart-magnify");
            Assert.That((model.Options.Value.Scale, model.ScaleY.Value, scroll.Offset), Is.EqualTo(fitted));
        }
    }

    [AvaloniaTest]
    public async Task Fit_selection_shows_a_key_at_the_end_at_the_left_margin_on_a_wide_view()
    {
        using var graph = await GraphScope.CreateAsync(elementStart: MediaTime.FromSeconds(20));
        graph.Model.Scene.Duration.Value = MediaTime.FromSeconds(22);
        graph.Second.KeyTime.Value = MediaTime.FromSeconds(2);
        graph.Model.SelectedView.Value!.SetSelection([graph.Second]);
        graph.Window.Width = 1660;
        HeadlessTestHelpers.Render();

        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        graph.View.Focus();
        graph.PressKey(Key.F, RawInputModifiers.Shift);

        double left = scroll.TranslatePoint(default, graph.Window)!.Value.X;
        HeadlessCapture.SaveIfRequested(graph.View, nameof(GraphEditorInteractionTests), "fit-selection-wide");
        Assert.That(graph.Position(graph.Second).X - left, Is.EqualTo(32).Within(0.5));
    }

    // The content is no higher than the view before the fit, and higher after it.
    [AvaloniaTest]
    public async Task The_first_fit_all_shows_every_key_when_it_makes_the_graph_scroll()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        graph.First.Value.Value = 0;
        graph.Second.Value.Value = 100;
        graph.Model.ScaleY.Value = 0.5;
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Assert.That(scroll.Extent.Height, Is.EqualTo(scroll.Viewport.Height), "the graph scrolls before the fit");

        graph.View.Focus();
        graph.FitAll();

        double top = scroll.TranslatePoint(default, graph.Window)!.Value.Y;
        double above = graph.Position(graph.Second).Y - top;
        double below = top + scroll.Viewport.Height - graph.Position(graph.First).Y;
        Assert.Multiple(() =>
        {
            Assert.That(scroll.Extent.Height, Is.GreaterThan(scroll.Viewport.Height));
            Assert.That(above, Is.EqualTo(32).Within(0.5), "room above the highest key");
            Assert.That(below, Is.EqualTo(32).Within(0.5), "room below the lowest key");
        });
    }

    [AvaloniaTest]
    public async Task The_first_vertical_zoom_keeps_the_pointer_anchor_when_it_makes_the_graph_scroll()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        graph.First.Value.Value = 0;
        graph.Second.Value.Value = 100;
        graph.Model.ScaleY.Value = 1;
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Assert.That(scroll.Extent.Height, Is.EqualTo(scroll.Viewport.Height), "the graph scrolls before the zoom");
        var ruler = graph.View.FindControl<GraphEditorScale>("verticalScale")!;
        Point pointer = ruler.TranslatePoint(new Point(20, 180), graph.Window)!.Value;
        double y = ruler.TranslatePoint(new Point(20, 180), scroll)!.Value.Y;
        graph.HitTest(pointer);
        double value = graph.Model.Baseline.Value - scroll.Offset.Y - y;

        graph.Window.MouseWheel(pointer, new Vector(0, 1), GraphScope.CommandModifier);

        Assert.Multiple(() =>
        {
            Assert.That(scroll.Extent.Height, Is.GreaterThan(scroll.Viewport.Height));
            Assert.That((graph.Model.Baseline.Value - scroll.Offset.Y - y) / graph.Model.ScaleY.Value,
                Is.EqualTo(value).Within(0.01), "the value under the pointer");
        });
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.None, false)]
    [TestCase(RawInputModifiers.Alt, false)]
    [TestCase(RawInputModifiers.None, true)]
    [TestCase(RawInputModifiers.Alt, true)]
    public async Task Command_shift_a_clears_selection_without_editing_keys(RawInputModifiers extra, bool speedGraph)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        graph.Model.IsSpeedGraph.Value = speedGraph;
        HeadlessTestHelpers.Render(3);
        int undo = graph.Model.HistoryManager.UndoCount;
        MediaTime playhead = graph.Model.CurrentTime.Value;
        graph.View.Focus();
        var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        graph.PressKey(Key.A, command | extra);
        Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));
        graph.PressKey(Key.A, command | extra | RawInputModifiers.Shift);
        Assert.That(Selected(graph), Is.Empty);
        Assert.That(graph.Model.SelectedView.Value!.SelectionCount.Value, Is.Zero);
        graph.PressKey(Key.A, command | extra);
        Assert.That(Selected(graph), Has.Length.EqualTo(2));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(playhead));
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(0.5));
        Assert.That(graph.Second.KeyTime.Value.ToSeconds(), Is.EqualTo(1.5));
    }

    [AvaloniaTest]
    [TestCase(KeyModifiers.Control, false)]
    [TestCase(KeyModifiers.Meta, false)]
    [TestCase(KeyModifiers.Control, true)]
    [TestCase(KeyModifiers.Meta, true)]
    public async Task Command_drag_selects_without_panning_or_seeking(KeyModifiers command, bool speedGraph)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        using var commandModifier = CommandModifierScope.Use(command);
        graph.Model.IsSpeedGraph.Value = speedGraph;
        graph.Model.Seek(MediaTime.FromSeconds(0.2));
        HeadlessTestHelpers.Render(3);
        graph.Click(graph.Position(graph.First));
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.First }));
        graph.Click(graph.Position(graph.Second), RawInputModifiers.Shift);
        Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));
        graph.Click(graph.Position(graph.First), RawInputModifiers.Shift);
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.Second }));
        graph.Click(new Point(500, 220));
        Assert.That(Selected(graph), Is.Empty);

        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Vector offset = scroll.Offset;
        MediaTime currentTime = graph.Model.CurrentTime.Value;
        int undo = graph.Model.HistoryManager.UndoCount;
        Point first = graph.Position(graph.First), second = graph.Position(graph.Second);
        graph.Drag(new Point(first.X - 15, Math.Min(first.Y, second.Y) - 15),
            new Point(second.X + 15, Math.Max(first.Y, second.Y) + 15), GraphScope.CommandModifier);
        Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));

        // Start inside the existing transform box, away from its handles.
        graph.Drag(second + new Vector(-12, 12), second + new Vector(12, -12), GraphScope.CommandModifier);
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.Second }));
        // Press above the lower key, inside the plot rather than its horizontal scrollbar.
        graph.Drag(first + new Vector(12, -12), first + new Vector(-12, 12), GraphScope.CommandModifier | RawInputModifiers.Shift);
        Assert.Multiple(() =>
        {
            Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));
            Assert.That(scroll.Offset, Is.EqualTo(offset));
            Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(currentTime));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
            Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        });
    }

    [AvaloniaTest]
    [TestCase(false, 0, 1f)]
    [TestCase(true, 0, 1f)]
    [TestCase(false, 75, 1.5f)]
    [TestCase(true, 75, 1.5f)]
    public async Task Plain_background_drag_seeks_without_scrolling_or_editing_keys(bool speedGraph, double offsetX, float scale)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Second.Easing.Value = new SplineEasing(0.25f, 0, 0.75f, 0.75f);
        graph.Model.Element!.Start.Value = MediaTime.FromSeconds(0.2);
        graph.Model.HistoryManager.Commit();
        graph.Model.IsSpeedGraph.Value = speedGraph;
        graph.Model.Options.Value = graph.Model.Options.Value with { Scale = scale };
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = graph.Model.ScrollOffset.Value.WithX(offsetX);
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        var panel = graph.View.FindControl<Panel>("graphPanel")!;
        Vector offset = scroll.Offset;
        int undo = graph.Model.HistoryManager.UndoCount;
        MediaTime sceneStart = graph.Model.Scene.Start.Value, duration = graph.Model.Scene.Duration.Value;
        var channel = graph.Model.SelectedView.Value!;
        Point first = graph.View.GetKeyPoint(channel.KeyFrames.Single(x => x.Model == graph.First));
        Point second = graph.View.GetKeyPoint(channel.KeyFrames.Single(x => x.Model == graph.Second));
        Point start = panel.TranslatePoint(new Point(MediaTime.FromSeconds(1).TimeToPixel(scale),
            (first.Y + 2 * second.Y) / 3), graph.Window)!.Value;
        Point end = start + new Vector(-MediaTime.FromSeconds(0.2).TimeToPixel(scale), -20);
        graph.HitTest(start);
        graph.Window.MouseDown(start, MouseButton.Left);
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)),
            "Pressing the plot seeks to global time, including scroll and zoom, without subtracting the element start.");
        graph.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.8)));
        graph.Window.MouseUp(end, MouseButton.Left);
        graph.Window.MouseMove(end + new Vector(40, -10));
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(scroll.Offset, Is.EqualTo(offset));
            Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));
            Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            Assert.That(graph.First.Value.Value, Is.EqualTo(100));
            Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
            Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.8)), "Hovering after release must not continue seeking.");
            Assert.That(graph.Model.Scene.Start.Value, Is.EqualTo(sceneStart));
            Assert.That(graph.Model.Scene.Duration.Value, Is.EqualTo(duration));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
            Assert.That(graph.View.FindControl<GraphEditorSelectionAdorner>("SelectionAdorner")!.Marquee, Is.Null);
        });

        graph.Window.MouseDown(start, MouseButton.Left);
        Point beforeZero = panel.TranslatePoint(new Point(-10, first.Y), graph.Window)!.Value;
        graph.Window.MouseMove(beforeZero, RawInputModifiers.LeftMouseButton);
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.Zero));
        graph.PressKey(Key.Escape);
        graph.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        graph.Window.MouseUp(end, MouseButton.Left);
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.Zero), "Escape must end the seek gesture.");
    }

    [AvaloniaTest]
    public async Task Selected_keys_move_together_clamp_as_a_group_and_undo_once()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        graph.Click(graph.Position(graph.First));
        graph.Click(graph.Position(graph.Second), RawInputModifiers.Shift);
        int undo = graph.Model.HistoryManager.UndoCount;
        Point start = graph.Position(graph.First);
        graph.Drag(start, start + new Vector(30, -20));
        Assert.Multiple(() =>
        {
            Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(0.7).Within(0.00001));
            Assert.That(graph.Second.KeyTime.Value.ToSeconds(), Is.EqualTo(1.7).Within(0.00001));
            Assert.That(graph.First.Value.Value, Is.EqualTo(140).Within(0.001));
            Assert.That(graph.Second.Value.Value, Is.EqualTo(540).Within(0.001));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        });
        Assert.That(graph.Model.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Render();
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        start = graph.Position(graph.First);
        graph.Drag(start, start + new Vector(-120, 0));
        Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Dragging_onto_an_occupied_frame_keeps_the_last_valid_position(bool speed, bool cancel)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        graph.Model.IsSpeedGraph.Value = speed;
        graph.Model.SelectedView.Value!.SetSelection([graph.First]);
        HeadlessTestHelpers.Render(3);
        Point start = graph.Position(graph.First);
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.HitTest(start);
        graph.Window.MouseDown(start, MouseButton.Left);
        graph.Window.MouseMove(start + new Vector(120, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(1.3).Within(0.00001));
        graph.Window.MouseMove(start + new Vector(150, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(1.3).Within(0.00001));
        Assert.That(graph.Second.KeyTime.Value.ToSeconds(), Is.EqualTo(1.5));
        Assert.That(graph.Animation.KeyFrames.Select(key => key.KeyTime.Value).Distinct().Count(), Is.EqualTo(2));
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.First }));
        if (cancel) graph.PressKey(Key.Escape);
        graph.Window.MouseUp(start + new Vector(150, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + (cancel ? 0 : 1)));
        if (!cancel) graph.Model.HistoryManager.Undo();
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(0.5));
        Assert.That(graph.Second.KeyTime.Value.ToSeconds(), Is.EqualTo(1.5));
        if (!cancel)
        {
            graph.Model.HistoryManager.Redo();
            Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(1.3).Within(0.00001));
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Group_retime_rejects_collisions_before_changing_values_or_handles(bool collapse)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var third = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2.5) }, Value = { Value = 200 } };
        graph.Animation.KeyFrames.Add(third);
        graph.Model.HistoryManager.Commit();
        var snapshot = new GraphEditorDragSnapshot(graph.Model.SelectedView.Value!);
        var easing = (SplineEasing)graph.Second.Easing.Value;
        var before = (easing.X1, easing.Y1, easing.X2, easing.Y2);
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.Model.HistoryManager.ExecuteInTransaction(() => snapshot.Apply(
            entry => (collapse ? 1 + entry.Time.ToSeconds() * 0.001 : entry.Time.ToSeconds() + 1, entry.Number + 10),
            collapse ? 0.001 : 1, 1, transformHandles: collapse));
        Assert.That(graph.Animation.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()), Is.EqualTo(new[] { 0.5, 1.5, 2.5 }));
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
        Assert.That((easing.X1, easing.Y1, easing.X2, easing.Y2), Is.EqualTo(before));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        snapshot.Apply(entry => (entry.Time.ToSeconds() + 0.6, entry.Number));
        Assert.That(graph.Animation.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()), Is.EqualTo(new[] { 1.1, 2.1, 2.5 }));
    }

    [AvaloniaTest]
    [TestCase(-1.0, 0.0, -1.0)]
    [TestCase(-1.0, 0.5, -0.5)]
    [TestCase(-1.0, -0.5, -1.0)]
    [TestCase(0.5, -1.0, 0.0)]
    public async Task Group_retime_stops_at_zero_or_where_a_key_was_before_it(double first, double delta, double expected)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.First.KeyTime.Value = MediaTime.FromSeconds(first);
        graph.Model.HistoryManager.Commit();
        var snapshot = new GraphEditorDragSnapshot(graph.Model.SelectedView.Value!);
        Assert.That(snapshot.Entries, Has.Length.EqualTo(2));

        Assert.That(snapshot.Apply(entry => (entry.Time.ToSeconds() + delta, entry.Number + 10)), Is.True);

        Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(expected)));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5 + expected - first)));
        Assert.That(graph.First.Value.Value, Is.EqualTo(110));
    }

    // -2/24 s lies between two frames at 30 fps, and the nearer one is earlier.
    [AvaloniaTest]
    [TestCase(0.0, false)]
    [TestCase(0.0, true)]
    [TestCase(-0.5, false)]
    public async Task Group_retime_keeps_a_negative_key_between_frames_from_moving_earlier(double delta, bool transform)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Model.Scene.FrameRate.Value = new Rational(30);
        MediaTime first = MediaTime.FromFrames(-2, new Rational(24));
        MediaTime second = MediaTime.FromFrames(34, new Rational(24));
        graph.First.KeyTime.Value = first;
        graph.Second.KeyTime.Value = second;
        graph.Model.HistoryManager.Commit();
        var snapshot = new GraphEditorDragSnapshot(graph.Model.SelectedView.Value!);

        Assert.That(snapshot.Apply(entry => (entry.Time.ToSeconds() + delta, entry.Number + 10), transformHandles: transform), Is.True);

        Assert.That(graph.First.KeyTime.Value, Is.EqualTo(first));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(second));
        Assert.That(graph.First.Value.Value, Is.EqualTo(110));
    }

    [AvaloniaTest]
    public async Task Crossing_keyframes_preserves_selection_and_escape_rolls_back_drag()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        Point start = graph.Position(graph.First);
        graph.Drag(start, start + new Vector(180, -20));
        Assert.That(graph.Animation.KeyFrames[1], Is.SameAs(graph.First));
        Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.7)));
        Assert.That(graph.First.Value.Value, Is.EqualTo(140));
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.First }));
        int undo = graph.Model.HistoryManager.UndoCount;
        start = graph.Position(graph.First);
        graph.Window.MouseDown(start, MouseButton.Left);
        graph.Window.MouseMove(start + new Vector(30, -10), RawInputModifiers.LeftMouseButton);
        graph.PressKey(Key.Escape);
        graph.Window.MouseUp(start + new Vector(30, -10), MouseButton.Left);
        Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.7)));
        Assert.That(graph.First.Value.Value, Is.EqualTo(140));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        Assert.That(graph.View.KeyTimeMoveState, Is.Null);
    }

    [AvaloniaTest]
    [TestCase(40, 8, 0.7666667, 100)]
    [TestCase(8, -40, 0.5, 180)]
    public async Task Shift_drag_constrains_the_selected_key_instead_of_moving_all(int dx, int dy, double seconds, double value)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        Point start = graph.Position(graph.First);
        graph.Drag(start, start + new Vector(dx, dy), RawInputModifiers.Shift);
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(seconds).Within(0.00001));
        Assert.That(graph.First.Value.Value, Is.EqualTo(value).Within(0.001));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
    }

    [AvaloniaTest]
    public async Task Easy_ease_in_out_changes_the_correct_side_and_delete_is_atomic()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        var third = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2.5) },
            Value = { Value = 200 },
            Easing = { Value = new SplineEasing(0.25f, 0.25f, 0.75f, 0.75f) }
        };
        graph.Animation.KeyFrames.Add(third);
        graph.Model.HistoryManager.Commit();
        HeadlessTestHelpers.Render();
        graph.Click(graph.Position(graph.Second));
        graph.PressKey(Key.F9, RawInputModifiers.Shift);
        var incoming = (SplineEasing)graph.Second.Easing.Value;
        var outgoing = (SplineEasing)third.Easing.Value;
        Assert.That(incoming.X2, Is.EqualTo(2f / 3));
        Assert.That(incoming.Y2, Is.EqualTo(1));
        Assert.That(outgoing.Y1, Is.EqualTo(1f / 3));
        graph.PressKey(Key.F9, GraphScope.ShortcutModifier);
        Assert.That(outgoing.X1, Is.EqualTo(1f / 3));
        Assert.That(outgoing.Y1, Is.Zero);
        Assert.That(incoming.Y2, Is.EqualTo(2f / 3));
        graph.PressKey(Key.A, GraphScope.ShortcutModifier);
        Assert.That(Selected(graph), Has.Length.EqualTo(3));
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.PressKey(Key.Delete);
        Assert.That(graph.Animation.KeyFrames, Is.Empty);
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Ruler_wheel_scrolls_only_the_hovered_axis(bool horizontal, bool shift)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false,
            scrollDetector: _ => throw new AssertionException("Ruler scrolling must not depend on the scroll device."));
        graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 2 };
        graph.Model.ScaleY.Value = 2;
        HeadlessTestHelpers.Render(3);
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Control ruler = horizontal ? graph.View.FindControl<Border>("RulerBar")!
            : graph.View.FindControl<GraphEditorScale>("verticalScale")!;
        Point pointer = ruler.TranslatePoint(horizontal ? new Point(180, 16) : new Point(20, 160), graph.Window)!.Value;
        graph.HitTest(pointer);
        int undo = graph.Model.HistoryManager.UndoCount;
        MediaTime playhead = graph.Model.CurrentTime.Value;
        foreach (Vector delta in new[] { new Vector(0, -1), new Vector(-1, 0), new Vector(-2, -1) })
        {
            graph.Model.ScrollOffset.Value = new Vector(75, 80);
            HeadlessTestHelpers.Render();
            graph.Window.MouseWheel(pointer, delta, shift ? RawInputModifiers.Shift : RawInputModifiers.None);
            HeadlessTestHelpers.Render();
            double amount = horizontal && delta.X != 0 ? delta.X : delta.Y != 0 ? delta.Y : delta.X;
            Assert.That(scroll.Offset.X, Is.EqualTo(horizontal ? 75 - amount * 50 : 75).Within(0.01));
            Assert.That(scroll.Offset.Y, Is.EqualTo(horizontal ? 80 : 80 - amount * 50).Within(0.01));
            Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(2));
            Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(2));
        }
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(playhead));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
    }

    [AvaloniaTest]
    [TestCase(false, KeyModifiers.Control, false)]
    [TestCase(false, KeyModifiers.Meta, false)]
    [TestCase(true, KeyModifiers.Control, false)]
    [TestCase(true, KeyModifiers.Meta, false)]
    [TestCase(true, KeyModifiers.Meta, true)]
    public async Task Ruler_zoom_uses_the_hovered_axis_and_keeps_the_pointer_anchor(bool horizontal, KeyModifiers command, bool autoHeight)
    {
        using var graph = await GraphScope.CreateAsync(light: command == KeyModifiers.Control, selectAll: false);
        using var commandModifier = CommandModifierScope.Use(command);
        graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 1 };
        graph.Model.ScaleY.Value = 2;
        graph.Model.AutoZoomHeight.Value = autoHeight;
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = new Vector(75, autoHeight ? graph.Model.ScrollOffset.Value.Y : 80);
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Control ruler = horizontal ? graph.View.FindControl<Border>("RulerBar")!
            : graph.View.FindControl<GraphEditorScale>("verticalScale")!;
        Point local = horizontal ? new Point(180, 16) : new Point(20, 160);
        Point pointer = ruler.TranslatePoint(local, graph.Window)!.Value;
        Point plotPointer = ruler.TranslatePoint(local, scroll)!.Value;
        graph.HitTest(pointer);
        int undo = graph.Model.HistoryManager.UndoCount;
        MediaTime playhead = graph.Model.CurrentTime.Value;
        foreach (RawInputModifiers modifier in new[] { RawInputModifiers.Alt, GraphScope.CommandModifier, GraphScope.CommandModifier | RawInputModifiers.Alt })
            foreach (Vector delta in new[] { new Vector(0, 1), new Vector(-1, 0) })
            {
                float scaleX = graph.Model.Options.Value.Scale;
                double scaleY = graph.Model.ScaleY.Value;
                Vector offset = scroll.Offset;
                double time = (offset.X + plotPointer.X) / scaleX;
                double value = (graph.Model.Baseline.Value - offset.Y - plotPointer.Y) / scaleY;
                graph.Window.MouseWheel(pointer, delta, modifier);
                HeadlessTestHelpers.Render();
                double factor = Math.Pow(1.2, delta.Y != 0 ? delta.Y : delta.X);
                Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(horizontal ? scaleX * factor : scaleX).Within(0.001));
                Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(horizontal ? scaleY : scaleY * factor).Within(0.001));
                if (horizontal)
                {
                    Assert.That((scroll.Offset.X + plotPointer.X) / graph.Model.Options.Value.Scale, Is.EqualTo(time).Within(0.01));
                    Assert.That(scroll.Offset.Y, Is.EqualTo(offset.Y).Within(0.01));
                }
                else
                {
                    Assert.That((graph.Model.Baseline.Value - scroll.Offset.Y - plotPointer.Y) / graph.Model.ScaleY.Value,
                        Is.EqualTo(value).Within(0.01));
                    Assert.That(scroll.Offset.X, Is.EqualTo(offset.X).Within(0.01));
                }
            }
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(playhead));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Ruler_pinch_zooms_the_hovered_axis_and_keeps_the_pointer_anchor(bool horizontal)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 1 };
        graph.Model.ScaleY.Value = 2;
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = new Vector(75, 80);
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Control ruler = horizontal ? graph.View.FindControl<Border>("RulerBar")!
            : graph.View.FindControl<GraphEditorScale>("verticalScale")!;
        Point local = horizontal ? new Point(180, 16) : new Point(20, 160);
        Point pointer = ruler.TranslatePoint(local, graph.Window)!.Value;
        Point plotPointer = ruler.TranslatePoint(local, scroll)!.Value;
        foreach (double delta in new[] { 0.2, -0.1 })
        {
            float scaleX = graph.Model.Options.Value.Scale;
            double scaleY = graph.Model.ScaleY.Value;
            Vector offset = scroll.Offset;
            double time = (offset.X + plotPointer.X) / scaleX;
            double value = (graph.Model.Baseline.Value - offset.Y - plotPointer.Y) / scaleY;

            PointerDeltaEventArgs args = Pinch(graph, pointer, delta);

            double factor = 1 + delta;
            Assert.That(args.Handled, Is.True);
            Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(horizontal ? scaleX * factor : scaleX).Within(0.001));
            Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(horizontal ? scaleY : scaleY * factor).Within(0.001));
            if (horizontal)
            {
                Assert.That((scroll.Offset.X + plotPointer.X) / graph.Model.Options.Value.Scale, Is.EqualTo(time).Within(0.01));
                Assert.That(scroll.Offset.Y, Is.EqualTo(offset.Y).Within(0.01));
            }
            else
            {
                Assert.That((graph.Model.Baseline.Value - scroll.Offset.Y - plotPointer.Y) / graph.Model.ScaleY.Value,
                    Is.EqualTo(value).Within(0.01));
                Assert.That(scroll.Offset.X, Is.EqualTo(offset.X).Within(0.01));
            }
        }
    }

    [AvaloniaTest]
    public async Task Ruler_zoom_at_the_time_scale_limit_does_not_pan()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 2 };
        graph.Model.ScaleY.Value = 2;
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = new Vector(75, 80);
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        var ruler = graph.View.FindControl<Border>("RulerBar")!;
        Point pointer = ruler.TranslatePoint(new Point(180, 16), graph.Window)!.Value;
        graph.HitTest(pointer);
        Vector before = scroll.Offset;
        graph.Window.MouseWheel(pointer, new Vector(0, 1), GraphScope.CommandModifier);
        HeadlessTestHelpers.Render();
        Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(2));
        Assert.That(scroll.Offset, Is.EqualTo(before));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Plot_wheel_preserves_gesture_axes_and_mouse_scroll_preference(bool swapped, bool touchpad)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false, scrollDetector: touchpad ? _ => true : null);
        var config = TestShell.Configuration.EditorConfig;
        bool previous = config.SwapTimelineScrollDirection.Value;
        try
        {
            config.SwapTimelineScrollDirection.Value = swapped;
            graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 2 };
            graph.Model.ScaleY.Value = 2;
            HeadlessTestHelpers.Render(3);
            var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
            Point pointer = scroll.TranslatePoint(new Point(180, 160), graph.Window)!.Value;
            graph.HitTest(pointer);
            foreach (RawInputModifiers modifiers in new[] { RawInputModifiers.None, RawInputModifiers.Shift })
            {
                foreach (var delta in new[] { new Vector(0, -1), new Vector(-1, 0), new Vector(-0.4, -0.7), new Vector(0.25, 0.5) })
                {
                    graph.Model.ScrollOffset.Value = new Vector(75, 80);
                    HeadlessTestHelpers.Render();
                    if (touchpad && !swapped && modifiers == RawInputModifiers.None)
                        HeadlessCapture.SaveIfRequested(graph.View, nameof(GraphEditorInteractionTests), $"scroll-{delta.X}-{delta.Y}-before");
                    graph.Window.MouseWheel(pointer, delta, modifiers);
                    HeadlessTestHelpers.Render();
                    if (touchpad && !swapped && modifiers == RawInputModifiers.None)
                        HeadlessCapture.SaveIfRequested(graph.View, nameof(GraphEditorInteractionTests), $"scroll-{delta.X}-{delta.Y}-after");
                    bool preserveAxes = touchpad || (swapped ^ (OperatingSystem.IsWindows() && modifiers == RawInputModifiers.Shift));
                    Assert.Multiple(() =>
                    {
                        Assert.That(scroll.Offset.X, Is.EqualTo(75 - (preserveAxes ? delta.X : delta.Y) * 50).Within(0.01));
                        Assert.That(scroll.Offset.Y, Is.EqualTo(80 - (preserveAxes ? delta.Y : delta.X) * 50).Within(0.01));
                        Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(2));
                        Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(2));
                    });
                }
            }
        }
        finally { config.SwapTimelineScrollDirection.Value = previous; }
    }

    [AvaloniaTest]
    public async Task Plot_scroll_tracks_native_gestures_momentum_and_mouse_wheel_changes()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var config = TestShell.Configuration.EditorConfig;
        bool previous = config.SwapTimelineScrollDirection.Value;
        try
        {
            config.SwapTimelineScrollDirection.Value = false;
            graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 2 };
            graph.Model.ScaleY.Value = 2;
            HeadlessTestHelpers.Render(3);
            var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
            Point pointer = scroll.TranslatePoint(new Point(180, 160), graph.Window)!.Value;
            graph.HitTest(pointer);
            IInputElement source = graph.Window.InputHitTest(pointer)!;
            using var devicePointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            ulong timestamp = 1;

            void ScrollAndAssert(bool expectedGesture, bool isInertial = false)
            {
                graph.Model.ScrollOffset.Value = new Vector(75, 80);
                HeadlessTestHelpers.Render();
                source.RaiseEvent(new PointerWheelEventArgs(
                    source, devicePointer, graph.Window, pointer, timestamp++, PointerPointProperties.None, KeyModifiers.None, new Vector(-0.4, -0.7))
                {
                    IsInertial = isInertial
                });
                HeadlessTestHelpers.Render();
                Assert.Multiple(() =>
                {
                    Assert.That(scroll.Offset.X, Is.EqualTo(expectedGesture ? 95 : 110).Within(0.01));
                    Assert.That(scroll.Offset.Y, Is.EqualTo(expectedGesture ? 115 : 100).Within(0.01));
                });
            }

            // Active gesture
            source.RaiseEvent(new PointerTouchPadWheelGestureStartedEventArgs(
                source, devicePointer, graph.Window, pointer, timestamp++, PointerPointProperties.None, KeyModifiers.None, isInertial: false));
            ScrollAndAssert(expectedGesture: true);
            source.RaiseEvent(new PointerTouchPadWheelGestureEndedEventArgs(
                source, devicePointer, graph.Window, pointer, timestamp++, PointerPointProperties.None, KeyModifiers.None));

            // Momentum (inertial) gesture
            source.RaiseEvent(new PointerTouchPadWheelGestureStartedEventArgs(
                source, devicePointer, graph.Window, pointer, timestamp++, PointerPointProperties.None, KeyModifiers.None, isInertial: true));
            ScrollAndAssert(expectedGesture: true, isInertial: true);
            source.RaiseEvent(new PointerTouchPadWheelGestureEndedEventArgs(
                source, devicePointer, graph.Window, pointer, timestamp++, PointerPointProperties.None, KeyModifiers.None)
            {
                IsInertial = true
            });

            // Regular mouse wheel (no gesture active)
            ScrollAndAssert(expectedGesture: false);

            // Next active gesture
            source.RaiseEvent(new PointerTouchPadWheelGestureStartedEventArgs(
                source, devicePointer, graph.Window, pointer, timestamp++, PointerPointProperties.None, KeyModifiers.None, isInertial: false));
            ScrollAndAssert(expectedGesture: true);
            source.RaiseEvent(new PointerTouchPadWheelGestureEndedEventArgs(
                source, devicePointer, graph.Window, pointer, timestamp++, PointerPointProperties.None, KeyModifiers.None));
        }
        finally { config.SwapTimelineScrollDirection.Value = previous; }
    }

    [AvaloniaTest]
    public void Native_scroll_registration_is_released_on_detach_and_window_close()
    {
        int registrations = 0;
        int removals = 0;
        var view = new GraphEditorView(_ => false, _ =>
        {
            registrations++;
            return System.Reactive.Disposables.Disposable.Create(() => removals++);
        });
        var first = new Window { Content = view };
        var second = new Window();
        try
        {
            first.Show();
            Assert.That(registrations, Is.EqualTo(1));
            first.Content = null;
            Assert.That(removals, Is.EqualTo(1));
            second.Content = view;
            second.Show();
            Assert.That(registrations, Is.EqualTo(2));
            second.Close();
            Assert.That(removals, Is.EqualTo(2));
        }
        finally
        {
            first.Close();
            second.Close();
        }
        Assert.That(removals, Is.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase(KeyModifiers.Control, false)]
    [TestCase(KeyModifiers.Meta, false)]
    [TestCase(KeyModifiers.Control, true)]
    [TestCase(KeyModifiers.Meta, true)]
    public async Task Plot_command_wheel_zooms_time_and_shift_zooms_value(KeyModifiers command, bool shift)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false,
            scrollDetector: _ => throw new AssertionException("Zoom must not depend on the scroll device."));
        using var commandModifier = CommandModifierScope.Use(command);
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        graph.Model.ScaleY.Value = 2;
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = new Vector(75, 80);
        HeadlessTestHelpers.Render();
        Point pointer = scroll.TranslatePoint(new Point(180, 160), graph.Window)!.Value;
        graph.HitTest(pointer);
        double time = (scroll.Offset.X + 180) / graph.Model.Options.Value.Scale;
        double value = (graph.Model.Baseline.Value - scroll.Offset.Y - 160) / graph.Model.ScaleY.Value;
        graph.Window.MouseWheel(pointer, new Vector(0, 1), GraphScope.CommandModifier | (shift ? RawInputModifiers.Shift : RawInputModifiers.None));
        HeadlessTestHelpers.Render();
        Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(shift ? 1 : 1.2).Within(0.001));
        Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(shift ? 2.4 : 2).Within(0.001));
        Assert.That((scroll.Offset.X + 180) / graph.Model.Options.Value.Scale, Is.EqualTo(time).Within(0.01));
        Assert.That((graph.Model.Baseline.Value - scroll.Offset.Y - 160) / graph.Model.ScaleY.Value, Is.EqualTo(value).Within(0.01));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Plot_pinch_zooms_time_and_shift_pinch_zooms_value(bool shift)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false,
            scrollDetector: _ => throw new AssertionException("Zoom must not depend on the scroll device."));
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        graph.Model.ScaleY.Value = 2;
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = new Vector(75, 80);
        HeadlessTestHelpers.Render();
        Point plotPointer = new(180, 160);
        Point pointer = scroll.TranslatePoint(plotPointer, graph.Window)!.Value;
        double time = (scroll.Offset.X + plotPointer.X) / graph.Model.Options.Value.Scale;
        double value = (graph.Model.Baseline.Value - scroll.Offset.Y - plotPointer.Y) / graph.Model.ScaleY.Value;

        PointerDeltaEventArgs args = Pinch(graph, pointer, 0.2, shift ? KeyModifiers.Shift : KeyModifiers.None);

        Assert.That(args.Handled, Is.True);
        Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(shift ? 1 : 1.2).Within(0.001));
        Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(shift ? 2.4 : 2).Within(0.001));
        Assert.That((scroll.Offset.X + plotPointer.X) / graph.Model.Options.Value.Scale, Is.EqualTo(time).Within(0.01));
        Assert.That((graph.Model.Baseline.Value - scroll.Offset.Y - plotPointer.Y) / graph.Model.ScaleY.Value,
            Is.EqualTo(value).Within(0.01));
    }

    [AvaloniaTest]
    public async Task Pinch_ignores_invalid_magnification_and_respects_auto_height()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        graph.Model.ScaleY.Value = 2;
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = new Vector(75, 80);
        HeadlessTestHelpers.Render();
        Point pointer = scroll.TranslatePoint(new Point(180, 160), graph.Window)!.Value;
        float scaleX = graph.Model.Options.Value.Scale;
        double scaleY = graph.Model.ScaleY.Value;
        Vector offset = scroll.Offset;
        foreach (double delta in new[] { -1, -2, double.NaN })
        {
            PointerDeltaEventArgs args = Pinch(graph, pointer, delta);
            Assert.That(args.Handled, Is.True);
            Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(scaleX));
            Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(scaleY));
            Assert.That(scroll.Offset, Is.EqualTo(offset));
        }

        graph.Model.AutoZoomHeight.Value = true;
        HeadlessTestHelpers.Render(3);
        scaleY = graph.Model.ScaleY.Value;
        var ruler = graph.View.FindControl<GraphEditorScale>("verticalScale")!;
        Point rulerPointer = ruler.TranslatePoint(new Point(20, 160), graph.Window)!.Value;
        PointerDeltaEventArgs rulerArgs = Pinch(graph, rulerPointer, 0.2);
        Assert.That(rulerArgs.Handled, Is.True);
        Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(scaleY));
    }

    [AvaloniaTest]
    public async Task Wheel_mapping_and_pointer_anchored_zoom_match_graph_navigation()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        var panel = graph.View.FindControl<Panel>("graphPanel")!;
        Point pointer = scroll.TranslatePoint(new Point(180, 160), graph.Window)!.Value;
        graph.HitTest(pointer);
        graph.Window.MouseWheel(pointer, new Vector(0, -1));
        HeadlessTestHelpers.Render();
        Assert.That(scroll.Offset.X, Is.GreaterThan(0));
        graph.Window.MouseWheel(pointer, new Vector(-1, 0));
        HeadlessTestHelpers.Render();
        Assert.That(scroll.Offset.Y, Is.GreaterThan(0));
        double time = (scroll.Offset.X + 180) / graph.Model.Options.Value.Scale;
        graph.Window.MouseWheel(pointer, new Vector(0, 1), RawInputModifiers.Alt);
        HeadlessTestHelpers.Render();
        Assert.That((scroll.Offset.X + 180) / graph.Model.Options.Value.Scale, Is.EqualTo(time).Within(0.01));
        double value = (graph.Model.Baseline.Value - scroll.Offset.Y - 160) / graph.Model.ScaleY.Value;
        graph.Window.MouseWheel(pointer, new Vector(0, 1), GraphScope.CommandModifier | RawInputModifiers.Shift);
        HeadlessTestHelpers.Render();
        Assert.That((graph.Model.Baseline.Value - scroll.Offset.Y - 160) / graph.Model.ScaleY.Value, Is.EqualTo(value).Within(0.01));
        var before = scroll.Offset;
        MediaTime playheadBeforePan = graph.Model.CurrentTime.Value;
        graph.Window.MouseDown(pointer, MouseButton.Middle);
        graph.Window.MouseMove(pointer + new Vector(-20, -10), RawInputModifiers.MiddleMouseButton);
        graph.Window.MouseUp(pointer + new Vector(-20, -10), MouseButton.Middle);
        HeadlessTestHelpers.Render();
        Assert.That(scroll.Offset.X, Is.EqualTo(before.X + 20).Within(0.01));
        Assert.That(scroll.Offset.Y, Is.EqualTo(before.Y + 10).Within(0.01));
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(playheadBeforePan));

        before = scroll.Offset;
        graph.View.Focus();
        graph.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        graph.Window.MouseDown(pointer, MouseButton.Left);
        graph.Window.MouseMove(pointer + new Vector(-10, -10), RawInputModifiers.LeftMouseButton);
        graph.Window.MouseUp(pointer + new Vector(-10, -10), MouseButton.Left);
        graph.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        HeadlessTestHelpers.Render();
        Assert.That(scroll.Offset.X, Is.EqualTo(before.X + 10).Within(0.01));
        Assert.That(scroll.Offset.Y, Is.EqualTo(before.Y + 10).Within(0.01));
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(playheadBeforePan));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Speed_graph_edits_influence_without_changing_key_values(bool light)
    {
        using var graph = await GraphScope.CreateAsync(light, separateHandles: true, selectAll: false);
        graph.Click(graph.Position(graph.First));
        graph.Click(graph.Position(graph.Second), RawInputModifiers.Shift);
        graph.PressKey(Key.F9);
        var graphType = graph.View.FindControl<ComboBox>("GraphTypePicker")!;
        graphType.SelectedIndex = 1;
        HeadlessTestHelpers.Render(3);
        Assert.That(graph.Model.IsSpeedGraph.Value, Is.True);
        var speed = graph.View.FindControl<GraphEditorSpeedGraph>("SpeedGraph")!;
        var panel = graph.View.FindControl<Panel>("graphPanel")!;
        double scale = graph.Model.Options.Value.Scale;
        double left = graph.First.KeyTime.Value.TimeToPixel((float)scale);
        double right = graph.Second.KeyTime.Value.TimeToPixel((float)scale);
        var easing = (SplineEasing)graph.Second.Easing.Value;
        var handle = panel.TranslatePoint(new Point(left + easing.X1 * (right - left), graph.Model.Baseline.Value), graph.Window)!.Value;
        graph.HitTest(handle);
        graph.Drag(handle, handle + new Vector(25, 0), RawInputModifiers.Alt);
        Assert.That(easing.X1, Is.GreaterThan(1f / 3));
        Assert.That(easing.Y1, Is.Zero.Within(0.001));
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
        graph.Model.IsSpeedGraph.Value = false;
        HeadlessTestHelpers.Render(3);
        Assert.That(graphType.SelectedIndex, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Transform_box_scales_time_and_value_and_is_one_undo()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        graph.Click(graph.Position(graph.First));
        graph.Click(graph.Position(graph.Second), RawInputModifiers.Shift);
        int undo = graph.Model.HistoryManager.UndoCount;
        // Bottom-right corner is away from both keyframes and their direction handles.
        Point first = graph.Position(graph.First), second = graph.Position(graph.Second);
        graph.Drag(new Point(second.X, first.Y), new Point(second.X + 75, first.Y + 50));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(graph.First.Value.Value, Is.EqualTo(0).Within(0.001));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
    }

    [AvaloniaTest]
    [TestCase("time", false)]
    [TestCase("time", true)]
    [TestCase("scale", false)]
    [TestCase("scale", true)]
    [TestCase("element", false)]
    [TestCase("element", true)]
    public async Task Selection_box_tracks_external_horizontal_changes_and_transforms_the_current_span(string change, bool light)
    {
        using var graph = await GraphScope.CreateAsync(light);
        // Linear segments do not emit control-point changes when their width changes.
        graph.Second.Easing.Value = new LinearEasing();
        graph.Model.HistoryManager.Commit();
        HeadlessTestHelpers.Render(3);
        var adorner = graph.View.FindControl<GraphEditorSelectionAdorner>("SelectionAdorner")!;

        Rect AssertSelectionBounds()
        {
            HeadlessTestHelpers.Render(3);
            Point first = graph.KeyFrame(graph.First).TranslatePoint(default, adorner)!.Value;
            Point second = graph.KeyFrame(graph.Second).TranslatePoint(default, adorner)!.Value;
            var expected = new Rect(first, second).Normalize();
            Assert.That(adorner.Selection, Is.Not.Null);
            Assert.That(adorner.Selection!.Value.X, Is.EqualTo(expected.X).Within(0.01));
            Assert.That(adorner.Selection.Value.Y, Is.EqualTo(expected.Y).Within(0.01));
            Assert.That(adorner.Selection.Value.Width, Is.EqualTo(expected.Width).Within(0.01));
            Assert.That(adorner.Selection.Value.Height, Is.EqualTo(expected.Height).Within(0.01));
            return expected;
        }

        Rect original = AssertSelectionBounds();
        switch (change)
        {
            case "time":
                graph.Second.KeyTime.Value = MediaTime.FromSeconds(1.8);
                break;
            case "scale":
                graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 2 };
                break;
            case "element":
                graph.Model.Element!.Start.Value = MediaTime.FromSeconds(0.3);
                break;
        }
        graph.Model.HistoryManager.Commit();
        Rect changed = AssertSelectionBounds();
        Assert.That(changed, Is.Not.EqualTo(original));
        if (change != "scale")
        {
            graph.Model.HistoryManager.Undo();
            Assert.That(AssertSelectionBounds(), Is.EqualTo(original));
            graph.Model.HistoryManager.Redo();
            Assert.That(AssertSelectionBounds(), Is.EqualTo(changed));
        }

        MediaTime time = graph.Second.KeyTime.Value;
        int undo = graph.Model.HistoryManager.UndoCount;
        Point handle = adorner.TranslatePoint(GraphEditorSelectionAdorner.HandlePoint(changed, 3), graph.Window)!.Value;
        double distance = MediaTime.FromSeconds(0.2).TimeToPixel(graph.Model.Options.Value.Scale);
        graph.Drag(handle, handle + new Vector(distance, 0), RawInputModifiers.Alt);
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(time + MediaTime.FromSeconds(0.2)));
        Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        AssertSelectionBounds();
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(time));
        Assert.That(AssertSelectionBounds(), Is.EqualTo(changed));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Command_z_pauses_playback_before_it_moves_the_history(bool redo)
    {
        using var graph = await GraphScope.CreateAsync();
        var editor = (EditViewModel)graph.Model.EditorContext;
        graph.Model.HistoryManager.Commit();
        graph.Second.Value.Value = 300;
        graph.Model.HistoryManager.Commit();
        if (redo) graph.Model.HistoryManager.Undo();
        float before = graph.Second.Value.Value;
        bool? playingWhenMoved = null;
        using IDisposable watch = graph.Second.Value.GetObservable()
            .Subscribe(value =>
            {
                if (value != before) playingWhenMoved ??= editor.Player.IsPlaying.Value;
            });
        editor.Player.IsPlaying.Value = true;

        graph.View.Focus();
        graph.PressKey(Key.Z, redo ? GraphScope.ShortcutModifier | RawInputModifiers.Shift : GraphScope.ShortcutModifier);
        // The key handler awaits the editor, which pauses the player first.
        await HeadlessTestHelpers.WaitUntilAsync(() => playingWhenMoved is not null);

        Assert.Multiple(() =>
        {
            Assert.That(graph.Second.Value.Value, Is.EqualTo(redo ? 300 : 500));
            Assert.That(playingWhenMoved, Is.False, "the history moves only after playback has paused");
        });
    }

    private static PointerDeltaEventArgs Pinch(GraphScope graph, Point point, double delta, KeyModifiers modifiers = KeyModifiers.None)
    {
        graph.HitTest(point);
        IInputElement source = graph.Window.InputHitTest(point)!;
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var args = new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent,
            source, pointer, graph.Window, point, 1, default, modifiers, new Vector(delta, delta));
        source.RaiseEvent(args);
        HeadlessTestHelpers.Render();
        return args;
    }

    private static IKeyFrame[] Selected(GraphScope graph) => graph.Model.SelectedView.Value!.KeyFrames
        .Where(x => x.IsSelected.Value).Select(x => x.Model).ToArray();
}
