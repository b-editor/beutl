using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using static Beutl.HeadlessUITests.EasingListHelper;
using GraphScope = Beutl.HeadlessUITests.GraphEditorContextMenuTests.GraphScope;

namespace Beutl.HeadlessUITests;

// The button in the graph editor's bar and the menus that change how the selected keyframes are reached.
[TestFixture]
public class GraphEditorEasingTests
{
    [AvaloniaTest]
    public async Task The_button_names_the_easing_of_the_selected_keyframes()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var third = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1.8) },
            Value = { Value = 200 },
            Easing = { Value = new BounceEaseOut() },
        };
        graph.Animation.KeyFrames.Add(third);
        HeadlessTestHelpers.Render(3);
        Button button = ListButton(graph);
        TextBlock name = button.GetVisualDescendants().OfType<TextBlock>().Single();
        EasingGraph curve = button.GetVisualDescendants().OfType<EasingGraph>().Single();
        Assert.That((button.IsEffectivelyEnabled, name.Text, curve.IsVisible), Is.EqualTo((false, Strings.Easing, false)));
        Rect[] icons = Icons();

        // A spline that goes straight is what a new keyframe has.
        Select(graph, graph.First);
        Assert.That((button.IsEffectivelyEnabled, name.Text), Is.EqualTo((true, GraphicsStrings.LinearEasing)));

        graph.Second.Easing.Value = new SpringEasing();
        HeadlessTestHelpers.Render(3);
        Assert.That((name.Text, curve.Easing), Is.EqualTo((GraphicsStrings.SpringEasing, graph.Second.Easing.Value)));

        Select(graph, graph.First, graph.Second, third);
        Assert.That((button.IsEffectivelyEnabled, name.Text, curve.IsVisible), Is.EqualTo((true, Strings.Easing_Several, false)));
        Assert.That(Icons(), Is.EqualTo(icons), "A longer name moves nothing else in the bar.");

        Rect[] Icons() => [.. graph.View.FindControl<WrapPanel>("GraphToolbar")!.Children.Where(child => child != button).Select(child => child.Bounds)];
    }

    // Keyframes that are selected by their places, and the later ends of the lines that they stand for.
    [TestCase("0", "1")]
    [TestCase("1", "2")]
    [TestCase("3", "3", Description = "Nothing follows the last one.")]
    [TestCase("1,2", "2", Description = "What is beside the two stays as it is.")]
    [TestCase("0,1,2,3", "1,2,3")]
    [TestCase("0,3", "1,3")]
    [TestCase("0,2,3", "1,3")]
    [TestCase("", "")]
    public void The_selected_keyframes_stand_for_the_lines_between_them(string selected, string expected)
    {
        IKeyFrame[] keyFrames = [.. Enumerable.Range(0, 4).Select(_ => new KeyFrame<float>())];
        IKeyFrame[] chosen = Pick(selected);
        Assert.That(KeyFrameEasings.FindLines(keyFrames, chosen.Contains), Is.EqualTo(Pick(expected)));
        Assert.That(KeyFrameEasings.FindLines([keyFrames[0]], keyFrames[0]), Is.Empty, "One alone has no line.");

        IKeyFrame[] Pick(string places) => [.. places.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(place => keyFrames[int.Parse(place)])];
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_right_click_on_a_line_opens_the_list_for_it(bool speed)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var third = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1.8) }, Value = { Value = 200 } };
        graph.Animation.KeyFrames.Add(third);
        graph.Model.IsSpeedGraph.Value = speed;
        HeadlessTestHelpers.Settle();
        graph.Model.HistoryManager.Commit("test setup");
        // Half of the way: the speed of a line that goes straight is the same all along.
        Point first = graph.Position(graph.First), second = graph.Position(graph.Second);
        Point middle = speed ? new Point((first.X + second.X) / 2, second.Y) : new Point((first.X + second.X) / 2, (first.Y + second.Y) / 2);

        graph.Window.MouseMove(middle + new Point(0, 30));
        Assert.That(graph.Model.MarkedLines.Value, Is.Empty);
        graph.Window.MouseMove(middle + new Point(0, 4));
        Assert.That(graph.Model.MarkedLines.Value, Is.EqualTo(new[] { graph.Second }));
        graph.RightClick(middle + new Point(0, 4));
        EasingPicker picker = PickerOf(() => graph.View.EasingList);
        HeadlessCapture.SaveIfRequested(graph.Window, nameof(GraphEditorEasingTests), speed ? "graph-line-speed" : "graph-line");
        Assert.Multiple(() =>
        {
            Assert.That(graph.BackgroundMenu.IsOpen, Is.False);
            Assert.That(graph.Model.SelectedView.Value!.KeyFrames.Where(item => item.IsSelected.Value).Select(item => item.Model),
                Is.EqualTo(new[] { graph.First, graph.Second }));
        });

        ChooseKind(picker, typeof(HoldEasing));
        Assert.Multiple(() =>
        {
            Assert.That(graph.Second.Easing.Value, Is.InstanceOf<HoldEasing>());
            Assert.That(third.Easing.Value, Is.Not.InstanceOf<HoldEasing>());
            Assert.That(graph.Model.MarkedLines.Value, Is.EqualTo(new[] { graph.Second }));
        });
        graph.View.EasingList!.Hide();
        graph.Window.MouseMove(new Point(5, 5));
        HeadlessTestHelpers.Settle();
        Assert.That(graph.Model.MarkedLines.Value, Is.Empty);

        // Beside the lines, and on those of a clip that cannot be edited, there is the menu of the background.
        graph.RightClick(middle + new Point(0, 30));
        Assert.That(graph.BackgroundMenu.IsOpen, Is.True);
        graph.BackgroundMenu.Hide();
        graph.Model.HistoryManager.Undo();
        graph.Model.Element!.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();
        graph.RightClick(middle);
        Assert.That((graph.BackgroundMenu.IsOpen, graph.View.EasingList.IsOpen), Is.EqualTo((true, false)));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task A_click_on_a_line_selects_its_two_ends_and_leaves_the_playhead(bool speed, bool locked)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var third = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1.8) }, Value = { Value = 200 } };
        graph.Animation.KeyFrames.Add(third);
        graph.Model.IsSpeedGraph.Value = speed;
        graph.Model.Element!.IsLocked.Value = locked;
        HeadlessTestHelpers.Settle();
        IKeyFrame[] Selected() => [.. graph.Model.SelectedView.Value!.KeyFrames.Where(item => item.IsSelected.Value).Select(item => item.Model)];
        // The speed does not change along a line that goes straight.
        Point first = graph.Position(graph.First), second = graph.Position(graph.Second), last = graph.Position(third);
        Point line = (speed ? new Point((first.X + second.X) / 2, second.Y) : (first + second) / 2) + new Point(0, 4);
        Point next = speed ? new Point((second.X + last.X) / 2, last.Y) : (second + last) / 2;
        MediaTime time = graph.Model.CurrentTime.Value;

        graph.Click(line);
        Assert.That((Selected(), graph.Model.CurrentTime.Value), Is.EqualTo((new[] { graph.First, graph.Second }, time)));
        graph.Click(next);
        Assert.That(Selected(), Is.EqualTo(new[] { graph.Second, third }));
        graph.Click(line, RawInputModifiers.Shift);
        Assert.That(Selected(), Is.EqualTo(new[] { graph.First, graph.Second, third }));

        // A drag seeks wherever it starts, and keeps the selection.
        graph.Window.MouseDown(line, MouseButton.Left);
        graph.Window.MouseMove(line + new Point(12, 0));
        graph.Window.MouseUp(line + new Point(12, 0), MouseButton.Left);
        Assert.That(graph.Model.CurrentTime.Value, Is.Not.EqualTo(time));
        Assert.That(Selected(), Has.Length.EqualTo(3));
        graph.Click(line + new Point(0, 40));
        Assert.That(Selected(), Is.Empty);
    }

    // A right click on one of several selected lines is for all of them, also where not both ends of the line are selected.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_right_click_on_a_line_of_the_selection_keeps_it(bool selectsAll)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var third = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1.8) }, Value = { Value = 200 } };
        graph.Animation.KeyFrames.Add(third);
        if (selectsAll) Select(graph, graph.First, graph.Second, third);
        else Select(graph, graph.First, third);
        Point first = graph.Position(graph.First), second = graph.Position(graph.Second);
        graph.RightClick((first + second) / 2);
        ChooseKind(PickerOf(() => graph.View.EasingList), typeof(HoldEasing));
        Assert.That(new[] { graph.Second, third }.Select(key => key.Easing.Value), Is.All.InstanceOf<HoldEasing>());
    }

    [AvaloniaTest]
    [TestCase(100, 500)]
    [TestCase(500, 100)]
    public async Task The_list_leaves_its_line_free(float from, float to)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        graph.Window.Width = 1200;
        graph.Window.Height = 900;
        graph.First.Value.Value = from;
        graph.Second.Value.Value = to;
        HeadlessTestHelpers.Settle();
        Point first = graph.Position(graph.First), second = graph.Position(graph.Second);
        graph.RightClick((first + second) / 2);
        EasingPicker picker = PickerOf(() => graph.View.EasingList);
        Control list = picker.FindAncestorOfType<FlyoutPresenter>()!;
        var area = new Rect(list.TranslatePoint(default, graph.Window)!.Value, list.Bounds.Size);
        Assert.That(DrawnLine.MeasureInside([first, second], area), Is.Zero);
        Assert.That(area.Inflate(12).Contains((first + second) / 2), Is.True, "It is beside the pointer.");
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_list_gives_the_selected_keyframes_an_easing_each_in_one_step(bool fromMenu)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var third = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1.8) },
            Value = { Value = 200 },
            Easing = { Value = new BounceEaseOut() },
        };
        graph.Animation.KeyFrames.Add(third);
        Select(graph, graph.First, graph.Second, third);
        graph.Model.HistoryManager.Commit("test setup");
        int undo = graph.Model.HistoryManager.UndoCount;

        EasingPicker picker = Open(graph, fromMenu);
        Assert.That((Ways(picker).SelectedIndex, ChosenKind(picker)), Is.EqualTo((-1, (string?)null)));
        ChooseKind(picker, typeof(SplineEasing));
        Assert.Multiple(() =>
        {
            Assert.That(graph.Second.Easing.Value, Is.InstanceOf<SplineEasing>());
            Assert.That(third.Easing.Value, Is.InstanceOf<SplineEasing>().And.Not.SameAs(graph.Second.Easing.Value));
            Assert.That(ChosenKind(picker), Is.EqualTo(GraphicsStrings.SplineEasing));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        });

        graph.Model.HistoryManager.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(third.Easing.Value, Is.InstanceOf<BounceEaseOut>());
        Assert.That(ChosenKind(picker), Is.Null);
    }

    // An undo puts the handles of a spline back and leaves the spline in its place.
    [AvaloniaTest]
    public async Task The_list_follows_the_handles_that_an_undo_puts_back()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var third = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1.8) },
            Value = { Value = 200 },
            Easing = { Value = new SplineEasing(0.2f, 0.3f, 0.7f, 0.9f) },
        };
        graph.Animation.KeyFrames.Add(third);
        var second = (SplineEasing)graph.Second.Easing.Value;
        HistoryManager history = graph.Model.HistoryManager;
        history.Commit("test setup");

        // Alone, it goes straight again, which reads as linear.
        second.X1 = 0.4f;
        history.Commit("move a handle");
        Select(graph, graph.First);
        EasingPicker picker = Open(graph, fromMenu: false);
        Assert.That(ChosenKind(picker), Is.EqualTo(GraphicsStrings.SplineEasing));
        history.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(ChosenKind(picker), Is.EqualTo(GraphicsStrings.LinearEasing));
        history.Redo();
        HeadlessTestHelpers.Render(2);
        Assert.That(ChosenKind(picker), Is.EqualTo(GraphicsStrings.SplineEasing));
        graph.View.EasingList!.Hide();

        // Two are alike again.
        graph.Second.Easing.Value = third.Easing.Value.Copy();
        history.Commit("test setup");
        ((SplineEasing)third.Easing.Value).X1 = 0.4f;
        history.Commit("move a handle");
        Select(graph, graph.First, graph.Second, third);
        picker = Open(graph, fromMenu: false);
        Assert.That(ChosenKind(picker), Is.Null);
        history.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(ChosenKind(picker), Is.EqualTo(GraphicsStrings.SplineEasing));
        history.Redo();
        HeadlessTestHelpers.Render(2);
        Assert.That(ChosenKind(picker), Is.Null);
    }

    [AvaloniaTest]
    public async Task A_preset_of_an_extension_is_marked_and_named_on_a_keyframe()
    {
        using var registration = TestShell.Library.RegisterItems(
        [
            new SingleTypeLibraryItem(
                KnownLibraryItemFormats.Easing, typeof(SplineEasing), "Soft", null, "Beutl.Tests.Graph.Soft",
                () => new SplineEasing(0.1f, 0f, 0.2f, 1f)),
            new SingleTypeLibraryItem(
                KnownLibraryItemFormats.Easing, typeof(SplineEasing), "Hard", null, "Beutl.Tests.Graph.Hard",
                () => new SplineEasing(0.8f, 0f, 0.9f, 1f)),
        ]);
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        Select(graph, graph.Second);
        EasingPicker picker = Open(graph, fromMenu: false);
        Click(Kinds(picker).Single(kind => ((EasingItem)kind.Tag!).DisplayName == "Hard"));
        graph.View.EasingList!.Hide();
        HeadlessTestHelpers.Render(3);

        Assert.That(ListButton(graph).GetVisualDescendants().OfType<TextBlock>().Single().Text, Is.EqualTo("Hard"));
        Assert.That(ChosenKind(Open(graph, fromMenu: false)), Is.EqualTo("Hard"));
    }

    [AvaloniaTest]
    public async Task The_values_of_a_spring_show_in_the_graph_and_are_one_step()
    {
        using var graph = await GraphScope.CreateAsync();
        graph.Second.Easing.Value = new SpringEasing(1f, 100f, 0f, 0f);
        graph.Model.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Render(3);
        int undo = graph.Model.HistoryManager.UndoCount;
        double height = graph.Model.MinHeight.Value;

        EasingPicker picker = Open(graph, fromMenu: false);
        HeadlessCapture.SaveIfRequested(graph.Window, nameof(GraphEditorEasingTests), "graph-easing-list");
        NumberEditor<float> damping = picker.GetVisualDescendants().OfType<NumberEditor<float>>()
            .Single(editor => editor.Name == "PART_SpringDampingEditor");
        Raise(damping, 50, PropertyEditor.ValueChangedEvent);
        Assert.That(((SpringEasing)graph.Second.Easing.Value).Damping, Is.EqualTo(50), "It shows before it is confirmed.");
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));

        Raise(damping, 100, PropertyEditor.ValueChangedEvent);
        Raise(damping, 100, PropertyEditor.ValueConfirmedEvent);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(((SpringEasing)graph.Second.Easing.Value).Damping, Is.EqualTo(100));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
            Assert.That(graph.Model.MinHeight.Value, Is.LessThan(height), "It swings no more.");
        });

        graph.Model.HistoryManager.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(((SpringEasing)graph.Second.Easing.Value).Damping, Is.Zero);
            Assert.That(damping.Value, Is.Zero);
            Assert.That(graph.Model.MinHeight.Value, Is.EqualTo(height).Within(0.5));
        });

        static void Raise(NumberEditor<float> editor, float value, RoutedEvent<PropertyEditorValueChangedEventArgs> routedEvent)
        {
            float old = editor.Value;
            editor.Value = value;
            editor.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(value, old, routedEvent));
        }
    }

    [AvaloniaTest]
    public async Task Escape_takes_back_a_drag_and_leaves_the_list_open()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        var spline = new SplineEasing(0.2f, 0.3f, 0.7f, 0.9f);
        graph.Second.Easing.Value = spline;
        Select(graph, graph.Second);
        graph.Model.HistoryManager.Commit("test setup");
        int undo = graph.Model.HistoryManager.UndoCount;
        EasingPicker picker = Open(graph, fromMenu: false);
        EasingCurveEditor curve = picker.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
        TopLevel window = TopLevel.GetTopLevel(curve)!;
        Rect plot = new Rect(curve.Bounds.Size).Deflate(12);

        window.MouseMove(At(0.2, 0.3));
        window.MouseDown(At(0.2, 0.3), MouseButton.Left);
        window.MouseMove(At(0.4, 0.5));
        Assert.That(graph.Second.Easing.Value, Is.Not.SameAs(spline));
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        window.MouseMove(At(0.6, 0.5));
        window.MouseUp(At(0.6, 0.5), MouseButton.Left);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(graph.Second.Easing.Value, Is.SameAs(spline));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
            Assert.That(graph.Model.HistoryManager.IsEditing, Is.False);
            Assert.That(graph.View.EasingList!.IsOpen, Is.True);
        });

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Settle();
        Assert.That(graph.View.EasingList!.IsOpen, Is.False);

        Point At(double x, double y)
            => curve.TranslatePoint(new Point(plot.X + (x * plot.Width), plot.Bottom - (y * plot.Height)), window)!.Value;
    }

    [AvaloniaTest]
    public async Task The_menu_of_a_keyframe_has_the_ways_and_keeps_the_kind()
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        graph.Second.Easing.Value = new SineEaseIn();
        Select(graph, graph.Second);
        graph.Model.HistoryManager.Commit("test setup");

        FAMenuFlyout menu = OpenMenu();
        FARadioMenuFlyoutItem[] ways = [.. menu.Items.OfType<FARadioMenuFlyoutItem>()];
        Assert.Multiple(() =>
        {
            Assert.That(ways.Select(way => way.Text), Is.EqualTo(new[]
            {
                GraphicsStrings.LinearEasing, EasingFamilies.GetName(EasingWay.In), EasingFamilies.GetName(EasingWay.Out),
                EasingFamilies.GetName(EasingWay.InOut),
            }));
            Assert.That(ways.Single(way => way.IsChecked), Is.SameAs(ways[1]));
            Assert.That(ItemDetail.GetText((Control)menu.Items[^1]!), Is.Null);
        });
        HeadlessCapture.SaveIfRequested(graph.Window, nameof(GraphEditorEasingTests), "graph-key-menu");
        Click(ways[2]);
        Assert.That(graph.Second.Easing.Value, Is.InstanceOf<SineEaseOut>());

        // One that is none of them has its name beside the item that opens the list.
        graph.Second.Easing.Value = new HoldEasing();
        menu = OpenMenu();
        Assert.That(menu.Items.OfType<FARadioMenuFlyoutItem>().Count(), Is.EqualTo(4), "They come once, however often the menu opens.");
        Assert.That(menu.Items.OfType<FARadioMenuFlyoutItem>().Any(way => way.IsChecked), Is.False);
        var more = (FAMenuFlyoutItem)menu.Items[^1]!;
        Assert.That((more.Text, ItemDetail.GetText(more)), Is.EqualTo((Strings.Easing_More, GraphicsStrings.HoldEasing)));
        Click(more);
        Assert.That(ChosenKind(PickerOf(() => graph.View.EasingList)), Is.EqualTo(GraphicsStrings.HoldEasing));

        FAMenuFlyout OpenMenu()
        {
            var key = graph.KeyFrame(graph.Second);
            var menu = (FAMenuFlyout)key.ContextFlyout!;
            menu.ShowAt(key);
            HeadlessTestHelpers.Render(2);
            return menu;
        }

        void Click(FAMenuFlyoutItem item)
        {
            item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            graph.KeyFrame(graph.Second).ContextFlyout!.Hide();
            HeadlessTestHelpers.Render(3);
        }
    }

    [AvaloniaTest]
    public async Task Value_graph_scroll_extent_includes_spring_overshoot()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var spring = new SpringEasing(1f, 100f, 0f, 0f);
        graph.Second.Easing.Value = spring;
        graph.Model.RefreshVerticalRange();
        GraphEditorViewViewModel channel = graph.Model.SelectedView.Value!;
        double min = 0, max = 0;
        channel.GetVerticalRange(ref min, ref max);
        GraphEditorKeyFrameViewModel last = channel.KeyFrames.Single(x => x.Model == graph.Second);
        double maxEased = Enumerable.Range(0, 129).Max(i => spring.Ease(i / 128f));
        double expected = last.StartY.Value + maxEased * (last.EndY.Value - last.StartY.Value);

        Assert.Multiple(() =>
        {
            Assert.That(maxEased, Is.GreaterThan(1.5), "The undamped spring overshoots the segment.");
            Assert.That(max, Is.GreaterThanOrEqualTo(expected - 1e-6));
            Assert.That(graph.Model.MinHeight.Value, Is.GreaterThan(expected + graph.Model.Padding));
        });
    }

    [AvaloniaTest]
    public async Task Spring_range_uses_conservative_bounds_for_both_graph_modes_and_decreasing_segments()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.First.Value.Value = 0;
        graph.Second.Value.Value = 1000;
        graph.Model.ScaleY.Value = 1;
        var spring = new SpringEasing(1f, 646809f, 0f, 0f);
        graph.Second.Easing.Value = spring;
        Assert.That(spring.TryGetOutputRange(out float easeMin, out float easeMax), Is.True);
        GraphEditorViewViewModel channel = graph.Model.SelectedView.Value!;

        double min = 0, max = 0;
        channel.GetGraphRange(ref min, ref max);
        double verticalMin = 0, verticalMax = 0;
        channel.GetVerticalRange(ref verticalMin, ref verticalMax);
        Assert.Multiple(() =>
        {
            Assert.That(max, Is.GreaterThanOrEqualTo(1000d * easeMax - 1e-6));
            Assert.That(verticalMax, Is.GreaterThanOrEqualTo(1000d * easeMax - 1e-6));
            Assert.That(min, Is.LessThanOrEqualTo(1000d * easeMin + 1e-6));
            Assert.That(verticalMin, Is.LessThanOrEqualTo(1000d * easeMin + 1e-6));
        });

        graph.First.Value.Value = 1000;
        graph.Second.Value.Value = 0;
        HeadlessTestHelpers.Settle();
        double decreasingMin = 0, decreasingMax = 0;
        channel.GetGraphRange(ref decreasingMin, ref decreasingMax);
        double verticalDecreasingMin = 0, verticalDecreasingMax = 0;
        channel.GetVerticalRange(ref verticalDecreasingMin, ref verticalDecreasingMax);
        Assert.Multiple(() =>
        {
            Assert.That(decreasingMin, Is.LessThanOrEqualTo(1000d - 1000d * easeMax + 1e-6));
            Assert.That(verticalDecreasingMin, Is.LessThanOrEqualTo(1000d - 1000d * easeMax + 1e-6));
            Assert.That(decreasingMax, Is.GreaterThanOrEqualTo(1000d - 1000d * easeMin - 1e-6));
            Assert.That(verticalDecreasingMax, Is.GreaterThanOrEqualTo(1000d - 1000d * easeMin - 1e-6));
        });
    }

    private static Button ListButton(GraphScope graph) => graph.View.FindControl<DropDownButton>("EasingButton")!;

    private static void Select(GraphScope graph, params IKeyFrame[] keyFrames)
    {
        graph.Model.SelectedView.Value!.SetSelection(keyFrames);
        HeadlessTestHelpers.Render(3);
    }

    private static EasingPicker Open(GraphScope graph, bool fromMenu)
    {
        if (fromMenu)
        {
            graph.BackgroundMenu.ShowAt(graph.View.FindControl<Panel>("graphPanel")!);
            HeadlessTestHelpers.Render();
            FAMenuFlyoutItem item = graph.BackgroundMenu.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Tag, "Easing"));
            Assert.That(item.IsEnabled, Is.True);
            item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            graph.BackgroundMenu.Hide();
        }
        else
        {
            Click(ListButton(graph));
        }

        return PickerOf(() => graph.View.EasingList);
    }
}
