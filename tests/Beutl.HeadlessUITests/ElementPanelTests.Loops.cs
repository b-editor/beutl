using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Point = Beutl.Graphics.Point;
using Size = Avalonia.Size;

namespace Beutl.HeadlessUITests;

// The window that says how a value goes on before and after its keyframes.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task The_loop_window_repeats_the_keyframes_with_one_click_which_the_curve_shows()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0.4, 10), (0.8, 60));
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);
        LoopView window = OpenLoop(panel, width);
        var loop = (LoopViewModel)window.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(Chosen(window), Is.EqualTo(Strings.Loop_None));
            Assert.That(loop.Curve.Value!.Range, Is.EqualTo(panel.Element.Range), "What is shown ends with the element.");
            Assert.That(loop.Curve.Value.Repeats, Is.Empty);
        });

        ClickKind(window, Strings.Loop_PingPong);
        Assert.Multiple(() =>
        {
            Assert.That(width.Expression?.ExpressionString, Is.EqualTo("LoopOut(LoopMode.PingPong)"));
            Assert.That(Chosen(window), Is.EqualTo(Strings.Loop_PingPong));
            Assert.That(loop.Curve.Value!.Repeats, Is.EqualTo(new[] { 0.6, 0.8, 1 }).Within(1e-9));
            // At 1.2 s of the element, one stretch after the last keyframe, the value is back at the first.
            Assert.That(loop.Curve.Value.Lines.Single().Values[360], Is.EqualTo(10).Within(0.01));
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });

        ClickKind(window, Strings.Loop_Offset);
        Assert.That(width.Expression?.ExpressionString, Is.EqualTo("LoopOut(LoopMode.Offset)"));
        panel.History.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(Chosen(window), Is.EqualTo(Strings.Loop_PingPong), "Each kind is one step of the history.");

        ClickKind(window, Strings.Loop_None);
        Assert.Multiple(() =>
        {
            Assert.That(width.HasExpression, Is.False);
            Assert.That(width.GetKeyFrameAnimation()?.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(Chosen(window), Is.EqualTo(Strings.Loop_None));
        });
    }

    [AvaloniaTest]
    public async Task The_side_of_a_loop_is_chosen_beside_it_and_stays_for_the_next_kind()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0.8, 10), (1.2, 60));
        HeadlessTestHelpers.Render(3);
        LoopView window = OpenLoop(panel, width);
        TabStrip sides = window.GetVisualDescendants().OfType<TabStrip>().Single();
        Assert.That(sides.IsEffectivelyVisible, Is.False, "Nothing goes on without a loop.");

        ClickKind(window, Strings.Loop_Cycle);
        HeadlessTestHelpers.Click(sides.ContainerFromIndex(2)!);
        HeadlessTestHelpers.Render(2);
        Assert.That(KeyFrameLoop.Find(width), Is.EqualTo(new KeyFrameLoop(LoopMode.Cycle, LoopSide.Both)));

        ClickKind(window, Strings.Loop_None);
        ClickKind(window, Strings.Loop_PingPong);
        Assert.Multiple(() =>
        {
            Assert.That(KeyFrameLoop.Find(width), Is.EqualTo(new KeyFrameLoop(LoopMode.PingPong, LoopSide.Both)));
            Assert.That(sides.SelectedIndex, Is.EqualTo(2));
            // Each side of the keyframes has two stretches of 0.4 s.
            Assert.That(((LoopViewModel)window.DataContext!).Curve.Value!.Repeats, Is.EqualTo(new[] { 0, 0.2, 0.8, 1 }).Within(1e-9));
        });
    }

    [AvaloniaTest]
    public async Task A_drag_on_the_curve_takes_the_playhead_along()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0.4, 10), (0.8, 60));
        HeadlessTestHelpers.Render(3);
        LoopView window = OpenLoop(panel, width);
        LoopGraph graph = window.GetVisualDescendants().OfType<LoopGraph>().Single();
        HeadlessTestHelpers.Click(graph);
        Assert.Multiple(() =>
        {
            Assert.That(panel.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(graph.Playhead, Is.EqualTo(0.5).Within(1e-9));
        });
    }

    [AvaloniaTest]
    public async Task A_loop_needs_two_keyframe_times_and_its_window_goes_with_them()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        KeyFrameAnimation<float> animation = Animate(width, (0.4, 10));
        HeadlessTestHelpers.Render(3);
        FAMenuFlyoutItem item = OpenMenuItem(panel, width);
        Assert.Multiple(() =>
        {
            Assert.That(item.IsVisible, Is.True);
            Assert.That(item.IsEnabled, Is.False);
            Assert.That(ToolTip.GetTip(item), Is.EqualTo(Strings.Loop_NeedsKeyFrames));
        });

        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 20 } }, out _);
        OpenLoop(panel, width);
        Assert.That(panel.Window.OpenedPopups.Count(popup => popup.IsOpen), Is.EqualTo(1));
        panel.Editor(width).RemoveAnimation();
        HeadlessTestHelpers.Render(3);
        Assert.That(panel.Window.OpenedPopups.Where(popup => popup.IsOpen), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Another_expression_stays_until_it_is_replaced()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0.4, 10), (0.8, 60));
        width.Expression = Expression.Create<float>("Value * 2");
        HeadlessTestHelpers.Render(3);
        LoopView window = OpenLoop(panel, width);
        Assert.Multiple(() =>
        {
            Assert.That(((LoopViewModel)window.DataContext!).OtherExpression.Value, Is.EqualTo("Value * 2"));
            Assert.That(window.GetVisualDescendants().OfType<LoopGraph>().Single().IsEffectivelyVisible, Is.False);
            Assert.That(((LoopViewModel)window.DataContext!).Curve.Value, Is.Null, "It would run the expression at each of its times.");
        });

        HeadlessTestHelpers.Click(window.FindControl<Button>("replaceButton")!);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(KeyFrameLoop.Find(width), Is.EqualTo(new KeyFrameLoop(LoopMode.Cycle, LoopSide.After)));
            Assert.That(Chosen(window), Is.EqualTo(Strings.Loop_Cycle));
            Assert.That(((LoopViewModel)window.DataContext!).Curve.Value, Is.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_value_of_several_numbers_has_a_line_for_each_and_one_that_is_no_number_does_not_add_up()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { FilterEffect = { Value = new DropShadow() } });
        var shadow = (DropShadow)((RectShape)panel.Object).FilterEffect.Value!;
        Animate(shadow.Position, (0.4, new Point(0, 5)), (0.8, new Point(20, 10)));
        Animate(shadow.ShadowOnly, (0.4, false), (0.8, true));
        ((FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        using var position = new LoopViewModel(panel.Editor(shadow.Position));
        using var only = new LoopViewModel(panel.Editor(shadow.ShadowOnly));
        position.SetMode(LoopMode.Offset);
        only.SetMode(LoopMode.Cycle);
        Assert.Multiple(() =>
        {
            Assert.That(position.CanCarryOn, Is.True);
            Assert.That(position.Curve.Value!.Lines.Select(line => line.Values[^1]), Is.EqualTo(new[] { 80, 25 }).Within(0.01));
            Assert.That(position.Curve.Value.Lines.Select(line => line.Color).Distinct().Count(), Is.EqualTo(2));
            Assert.That(only.CanCarryOn, Is.False);
            Assert.That(KeyFrameLoop.Find(shadow.ShadowOnly), Is.EqualTo(new KeyFrameLoop(LoopMode.Cycle, LoopSide.After)));
        });
    }

    [AvaloniaTest]
    public async Task A_loop_shows_behind_the_name_on_the_timeline_and_in_the_graph_editor()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        KeyFrameAnimation<float> animation = Animate(width, (0.4, 10), (0.8, 60));
        HeadlessTestHelpers.Render(3);
        MovementButton button = panel.Field(width).GetVisualDescendants().OfType<MovementButton>().Single();
        Assert.That(button.Content, Is.InstanceOf<Beutl.Controls.EasingGraph>());
        using var keyTimes = new ElementKeyTimes(panel.Element) { IsShown = true };
        using var graph = new GraphEditorViewModel(panel.EditorContext, animation, panel.Element);
        Assert.That(graph.FindLoopedTimes(), Is.Null);

        using var loop = new LoopViewModel(panel.Editor(width));
        loop.SetMode(LoopMode.PingPong);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That((button.Content as LoopKindIcon)?.Mode, Is.EqualTo(LoopMode.PingPong));
            Assert.That(ToolTip.GetTip(button) as string, Does.Contain(Strings.Loop_PingPong));
            Assert.That(keyTimes.Times.Value, Has.Count.EqualTo(2));
            Assert.That(keyTimes.Repeats.Value, Is.EqualTo(new[] { 1.2, 1.6, 2 }.Select(MediaTime.FromSeconds)));
            Assert.That(graph.FindLoopedTimes(), Is.EqualTo(new[] { 1.4, 1.8 }.Select(MediaTime.FromSeconds)));
            Assert.That(graph.ReadLoop(graph.Views[0], MediaTime.FromSeconds(2.2)), Is.EqualTo(10).Within(0.01));
        });

        loop.SetMode(null);
        HeadlessTestHelpers.Render(2);
        Assert.That((button.Content is LoopKindIcon, keyTimes.Repeats.Value.Count), Is.EqualTo((false, 0)));
    }

    [AvaloniaTest]
    public async Task An_element_that_ends_before_its_last_keyframe_shows_the_loop_as_far_as_it_goes()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0.4, 10), (1.2, 60));
        panel.Element.Length.Value = MediaTime.FromSeconds(1);
        HeadlessTestHelpers.Render(3);
        LoopView window = OpenLoop(panel, width);
        ClickKind(window, Strings.Loop_PingPong);
        LoopCurve curve = ((LoopViewModel)window.DataContext!).Curve.Value!;
        Assert.That((curve.First, curve.Last, curve.Repeats.Count), Is.EqualTo((0.4, 1.0, 0)));
    }

    [AvaloniaTest]
    public async Task The_graph_editor_shows_the_loop_of_a_separated_component()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { FilterEffect = { Value = new DropShadow() } });
        IExpressionProperty<Point> position = ((DropShadow)((RectShape)panel.Object).FilterEffect.Value!).Position;
        Animate(position, (0.4, new Point(0, 5)), (0.8, new Point(20, 10)));
        var x = (IExpressionProperty<float>)((IComponentAnimation)ComponentAnimations.Separate(position)).Components[0];
        x.Expression = Expression.Create<float>(new KeyFrameLoop(LoopMode.PingPong, LoopSide.Both).ToExpression());
        using var graph = new GraphEditorViewModel(panel.EditorContext, x.GetKeyFrameAnimation()!, panel.Element);
        Assert.Multiple(() =>
        {
            Assert.That(graph.FindLoopedTimes(), Is.EqualTo(new[] { 0.4, 0.8 }.Select(MediaTime.FromSeconds)));
            Assert.That(graph.LoopsBefore.Value, Is.True);
            Assert.That(graph.ReadLoop(graph.Views[0], MediaTime.FromSeconds(1.2)), Is.EqualTo(0).Within(0.01));
        });
    }

    [AvaloniaTest]
    public async Task The_graph_editor_shows_the_loop_of_a_value_whose_components_are_separated()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { FilterEffect = { Value = new DropShadow() } });
        IExpressionProperty<Point> position = ((DropShadow)((RectShape)panel.Object).FilterEffect.Value!).Position;
        Animate(position, (0.4, new Point(0, 5)), (0.8, new Point(20, 10)));
        position.Expression = Expression.Create<Point>(new KeyFrameLoop(LoopMode.PingPong, LoopSide.Both).ToExpression());
        IReadOnlyList<IProperty> components = ((IComponentAnimation)ComponentAnimations.Separate(position)).Components;
        using var x = new GraphEditorViewModel(panel.EditorContext, components[0].GetKeyFrameAnimation()!, panel.Element);
        using var y = new GraphEditorViewModel(panel.EditorContext, components[1].GetKeyFrameAnimation()!, panel.Element);
        Assert.Multiple(() =>
        {
            Assert.That(x.FindLoopedTimes(), Is.EqualTo(new[] { 0.4, 0.8 }.Select(MediaTime.FromSeconds)));
            Assert.That(x.LoopsBefore.Value, Is.True);
            Assert.That(x.ReadLoop(x.Views[0], MediaTime.FromSeconds(1.2)), Is.EqualTo(0).Within(0.01));
            Assert.That(x.ReadLoop(x.Views[0], MediaTime.FromSeconds(1.6)), Is.EqualTo(20).Within(0.01));
            Assert.That(y.ReadLoop(y.Views[0], MediaTime.FromSeconds(1.2)), Is.EqualTo(5).Within(0.01));
        });

        position.Expression = null;
        Assert.That((x.FindLoopedTimes(), x.LoopsBefore.Value), Is.EqualTo(((MediaTime[]?)null, false)));
    }

    [AvaloniaTest]
    public async Task An_element_far_from_its_keyframes_shows_the_part_of_it_that_is_next_to_them()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (10, 10), (10.4, 60));
        var loop = new KeyFrameLoop(LoopMode.PingPong, LoopSide.Both);
        width.Expression = Expression.Create<float>(loop.ToExpression());
        LoopCurve before = LoopCurve.Create([width], loop, new Media.TimeRange(MediaTime.Zero, MediaTime.FromSeconds(2)))!;
        LoopCurve after = LoopCurve.Create([width], loop, new Media.TimeRange(MediaTime.FromSeconds(30), MediaTime.FromSeconds(2)))!;
        Assert.Multiple(() =>
        {
            Assert.That((before.Range.Start.ToSeconds(), before.Range.End.ToSeconds()), Is.EqualTo((0.4, 2.0)).Within(1e-6));
            Assert.That((after.Range.Start.ToSeconds(), after.Range.End.ToSeconds()), Is.EqualTo((30.0, 31.6)).Within(1e-6));
            Assert.That((before.First, before.Last, after.First, after.Last), Is.EqualTo((1.0, 1.0, 0.0, 0.0)));
            foreach (LoopCurve curve in new[] { before, after })
            {
                Assert.That(curve.Repeats, Has.Count.GreaterThanOrEqualTo(4));
                double[] values = curve.Lines.Single().Values;
                Assert.That((values.Min(), values.Max()), Is.EqualTo((10.0, 60.0)).Within(0.5));
            }
        });
    }

    [AvaloniaTest]
    public async Task The_graph_editor_draws_how_a_loop_goes_on_to_the_ends_of_the_element()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape(), start: 1);
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        KeyFrameAnimation<float> animation = Animate(width, (0.4, 10), (0.8, 60));
        using var graph = new GraphEditorViewModel(panel.EditorContext, animation, panel.Element);
        graph.Options.Value = graph.Options.Value with { Scale = 1 };
        var window = new Window
        {
            Content = new GraphEditorLoopLines { DataContext = graph, Viewport = new Size(700, 700) },
            Background = Avalonia.Media.Brushes.Black,
            Width = 700,
            Height = 700,
        };
        try
        {
            window.Show();
            Assert.That(ReadDrawn(window), Is.Empty);

            // The control sees the expression change.
            width.Expression = Expression.Create<float>(new KeyFrameLoop(LoopMode.PingPong, LoopSide.Both).ToExpression());
            PixelPoint[] drawn = ReadDrawn(window);
            double start = PixelOf(panel.Element.Range.Start), first = PixelOf(MediaTime.FromSeconds(1.4));
            double last = PixelOf(MediaTime.FromSeconds(1.8)), end = PixelOf(panel.Element.Range.End);
            Assert.Multiple(() =>
            {
                Assert.That(drawn.Where(point => point.X > first + 2 && point.X < last - 2), Is.Empty);
                foreach ((double from, double to) in new[] { (start, first), (last, end) })
                {
                    PixelPoint[] side = [.. drawn.Where(point => Math.Abs(point.X - from) < 3 || (point.X > from && point.X < to + 3))];
                    Assert.That(side.Min(point => point.X), Is.EqualTo(from).Within(6));
                    Assert.That(side.Max(point => point.X), Is.EqualTo(to).Within(6));
                    // Back and forth between the values of the two keyframes.
                    Assert.That(side.Min(point => point.Y), Is.EqualTo(graph.Baseline.Value - (60 * graph.ScaleY.Value)).Within(6));
                    Assert.That(side.Max(point => point.Y), Is.EqualTo(graph.Baseline.Value - (10 * graph.ScaleY.Value)).Within(6));
                }

                Assert.That(drawn.Where(point => point.X < start - 2 || point.X > end + 2), Is.Empty);
            });
        }
        finally
        {
            window.Close();
        }

        double PixelOf(MediaTime time) => time.TimeToPixel(graph.Options.Value.Scale);
    }

    [AvaloniaTest]
    public void The_timeline_draws_a_repeated_keyframe_as_an_outline_and_a_keyframe_over_it()
    {
        const int size = 21;
        double second = MediaTime.FromSeconds(1).TimeToPixel(1);
        var marks = new ElementKeyFrameMarks
        {
            Times = [MediaTime.FromSeconds(1)],
            Repeats = [MediaTime.FromSeconds(1), MediaTime.FromSeconds(2)],
            Fill = Avalonia.Media.Brushes.White,
        };
        var window = new Window { Content = marks, Background = Avalonia.Media.Brushes.Black, Width = 3 * second, Height = size };
        try
        {
            window.Show();
            PixelPoint[] drawn = ReadDrawn(window);
            Assert.Multiple(() =>
            {
                Assert.That(drawn, Does.Contain(new PixelPoint((int)second, size / 2)));
                Assert.That(drawn, Does.Not.Contain(new PixelPoint((int)(2 * second), size / 2)));
                Assert.That(drawn.Count(point => Math.Abs(point.X - (2 * second)) <= ElementKeyFrameMarks.MarkSize), Is.GreaterThan(8));
                Assert.That(drawn, Has.All.Matches<PixelPoint>(point
                    => new[] { second, 2 * second }.Any(x => Math.Abs(point.X - x) <= ElementKeyFrameMarks.MarkSize)));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Escape_closes_the_loop_window()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        IExpressionProperty<float> width = ((RectShape)panel.Object).Width;
        Animate(width, (0.4, 10), (0.8, 60));
        HeadlessTestHelpers.Render(3);
        LoopView window = OpenLoop(panel, width);
        Kinds(window).First().Focus();
        TopLevel.GetTopLevel(window)!.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That(panel.Window.OpenedPopups.Where(popup => popup.IsOpen), Is.Empty);
    }

    // The row of the position in the list of every property gives X and Y one expression, and each has a field in the panel.
    [AvaloniaTest]
    public async Task A_loop_that_two_values_share_is_read_from_each_and_a_change_is_for_one_alone()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var translate = (TranslateTransform)panel.Transforms[0];
        Animate(translate.X, (0.2, 0), (0.4, 10));
        Animate(translate.Y, (0.2, 0), (0.4, 10), (0.8, 30));
        Assert.That(ComponentExpression<Point, float>.TryParse(
            new KeyFrameLoop(LoopMode.PingPong, LoopSide.After).ToExpression(), out IExpression<float>[]? shared, out _), Is.True);
        translate.X.Expression = shared![0];
        translate.Y.Expression = shared[1];
        HeadlessTestHelpers.Render(3);
        using var keyTimes = new ElementKeyTimes(panel.Element) { IsShown = true };
        using var loop = new LoopViewModel(panel.Editor(translate.X));
        Assert.Multiple(() =>
        {
            Assert.That(loop.Loop.Value, Is.EqualTo(new KeyFrameLoop(LoopMode.PingPong, LoopSide.After)));
            Assert.That(loop.OtherExpression.Value, Is.Null);
            // Both go back and forth over the keyframes of both.
            Assert.That(keyTimes.Repeats.Value, Is.EqualTo(new[] { 1.2, 1.4, 1.6, 2 }.Select(MediaTime.FromSeconds)));
        });

        using var graph = new GraphEditorViewModel(panel.EditorContext, translate.X.GetKeyFrameAnimation()!, panel.Element);
        int changes = 0;
        using IDisposable subscription = graph.ObserveLoop().Subscribe(_ => changes++);
        int before = changes;
        Assert.That(loop.Curve.Value!.TimeAt(loop.Curve.Value.Last).ToSeconds(), Is.EqualTo(0.8).Within(1e-6));
        translate.Y.GetKeyFrameAnimation()!.KeyFrames[2].KeyTime.Value = MediaTime.FromSeconds(1);
        Assert.Multiple(() =>
        {
            Assert.That(loop.Curve.Value!.TimeAt(loop.Curve.Value.Last).ToSeconds(), Is.EqualTo(1).Within(1e-6));
            Assert.That(changes, Is.GreaterThan(before));
        });

        loop.SetMode(LoopMode.Cycle);
        Assert.Multiple(() =>
        {
            Assert.That(loop.Loop.Value, Is.EqualTo(new KeyFrameLoop(LoopMode.Cycle, LoopSide.After)));
            Assert.That(translate.X.Evaluate(new EvaluationContext(MediaTime.FromSeconds(0.5))), Is.EqualTo(5).Within(0.01));
            Assert.That(KeyFrameLoop.Find(translate.Y)?.Mode, Is.EqualTo(LoopMode.PingPong));
        });
    }

    private static PixelPoint[] ReadDrawn(Window window)
    {
        HeadlessTestHelpers.Render(2);
        using WriteableBitmap frame = window.CaptureRenderedFrame()!;
        return
        [
            .. from y in Enumerable.Range(0, frame.PixelSize.Height)
               from x in Enumerable.Range(0, frame.PixelSize.Width)
               let point = new PixelPoint(x, y)
               where HeadlessTestHelpers.ReadPixel(frame, point) != (0, 0, 0)
               select point
        ];
    }

    // The menu as it is once it has opened, which is when the item learns whether it can be used.
    private static FAMenuFlyoutItem OpenMenuItem(Panel_ panel, IProperty property)
    {
        PropertyEditorMenu menu = panel.Field(property).GetVisualDescendants().OfType<PropertyEditorMenu>().Single();
        FAMenuFlyoutItem item = menu.FindMenuItem("loopItem")!;
        var flyout = (FAMenuFlyout)menu.FindControl<Button>("menuButton")!.ContextFlyout!;
        flyout.ShowAt(panel.Field(property));
        HeadlessTestHelpers.Render(2);
        flyout.Hide();
        HeadlessTestHelpers.Render(2);
        return item;
    }

    private static LoopView OpenLoop(Panel_ panel, IProperty property)
    {
        FAMenuFlyoutItem item = OpenMenuItem(panel, property);
        Assert.That(item.IsEnabled, Is.True);
        item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        HeadlessTestHelpers.Render(4);
        return panel.Window.OpenedPopups.Select(popup => popup.Child).OfType<Control>()
            .SelectMany(child => child.GetVisualDescendants().OfType<LoopView>()).Single();
    }

    private static string? Chosen(LoopView window)
        => Kinds(window).SingleOrDefault(kind => kind.IsChecked == true) is { } chosen ? NameOf(chosen) : null;

    private static void ClickKind(LoopView window, string name)
    {
        HeadlessTestHelpers.Click(Kinds(window).Single(kind => NameOf(kind) == name));
        HeadlessTestHelpers.Render(2);
    }

    private static IEnumerable<RadioButton> Kinds(LoopView window) => window.GetVisualDescendants().OfType<RadioButton>();

    private static string? NameOf(Control control) => Avalonia.Automation.AutomationProperties.GetName(control);
}
