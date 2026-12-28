using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Editor.Components.DelayAnimationProperties.ViewModels;
using Beutl.Editor.Components.DelayAnimationProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Testing.Headless;
using Point = Avalonia.Point;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The chart above the fields of Delay Animation, which shows when each part moves.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task The_chart_of_a_delay_has_a_bar_for_each_character_in_the_order_they_start()
    {
        using Panel_ panel = await OpenDelayAsync("ABCD", start: 1);
        DelayAnimationEffect delay = DelayOf(panel);
        DelayChart chart = await ChartAsync(panel, shown => shown?.Rows.Count == 4);
        Assert.Multiple(() =>
        {
            Assert.That(chart.Rows.Select(row => row.Name), Is.EqualTo(new[] { "A", "B", "C", "D" }));
            Assert.That(chart.Rows.Select(row => row.Start), Is.EqualTo(new[] { 0, 0.1, 0.2, 0.3 }).Within(1e-6));
            Assert.That(chart.First, Is.EqualTo(1.2).Within(1e-6), "On the scene's clock.");
            Assert.That(chart.Length, Is.EqualTo(0.5).Within(1e-6));
            Assert.That(chart.LastStart, Does.Contain(0.3.ToString("0.00")));
        });

        delay.Order.Value = DelayAnimationOrder.Reverse;
        chart = await ChartAsync(panel, shown => shown?.Rows[0].Start > 0);
        Assert.That(chart.Rows.Select(row => row.Start), Is.EqualTo(new[] { 0.3, 0.2, 0.1, 0 }).Within(1e-6));

        delay.DelayMode.Value = DelayAnimationMode.Total;
        chart = await ChartAsync(panel, shown => shown?.Rows[0].Start < 0.2);
        Assert.That(chart.Rows.Select(row => row.Start), Is.EqualTo(new[] { 0.1, 0.0667, 0.0333, 0 }).Within(1e-3));
    }

    [AvaloniaTest]
    public async Task The_chart_counts_in_the_unit_that_starts_together()
    {
        using Panel_ panel = await OpenDelayAsync("one two\nthree");
        DelayAnimationEffect delay = DelayOf(panel);
        await ChartAsync(panel, shown => shown?.Rows.Count == 11);
        delay.Unit.Value = TextAnimationUnit.Words;
        DelayChart words = await ChartAsync(panel, shown => shown?.Rows.Count == 3);
        delay.Unit.Value = TextAnimationUnit.Lines;
        DelayChart lines = await ChartAsync(panel, shown => shown?.Rows.Count == 2);
        Assert.Multiple(() =>
        {
            Assert.That(words.Rows.Select(row => row.Name), Is.EqualTo(new[] { "one", "two", "three" }));
            Assert.That(words.Count, Is.EqualTo(string.Format(GraphicsStrings.DelayAnimationEffect_Chart_Words, 3)));
            Assert.That(lines.Rows.Select(row => row.Name), Is.EqualTo(new[] { "one two", "three" }));
        });

        // An order across the lines moves each of them as a whole, whatever the unit is.
        delay.Unit.Value = TextAnimationUnit.Characters;
        await ChartAsync(panel, shown => shown?.Rows.Count == 11);
        delay.Order.Value = DelayAnimationOrder.TopToBottom;
        lines = await ChartAsync(panel, shown => shown?.Rows.Count == 2);
        Assert.That(lines.Count, Is.EqualTo(string.Format(GraphicsStrings.DelayAnimationEffect_Chart_Lines, 2)));
    }

    [AvaloniaTest]
    public async Task The_chart_of_a_shape_and_a_text_counts_parts()
    {
        using Panel_ panel = await OpenDelayAsync(() => new DrawableGroup
        {
            Children =
            {
                new RectShape { Width = { Value = 50 }, Height = { Value = 50 } },
                new TextBlock { Text = { Value = "AB" }, Size = { Value = 60 }, SplitByCharacters = { Value = true } },
            },
        });
        DelayChart chart = await ChartAsync(panel, shown => shown?.Rows.Count == 3);
        Assert.Multiple(() =>
        {
            Assert.That(chart.Rows.Select(row => row.Name), Is.EqualTo(new[] { "1", "A", "B" }));
            Assert.That(chart.Count, Is.EqualTo(string.Format(GraphicsStrings.DelayAnimationEffect_Chart_Parts, 3)));
        });
    }

    [AvaloniaTest]
    public async Task The_chart_shows_an_effect_that_is_taken_from_another_element()
    {
        using Panel_ panel = await OpenDelayAsync("ABCD");
        var rise = new TranslateTransform();
        var other = new TransformEffect { Transform = { Value = rise } };
        await TestShell.AddElementAsync(
            panel.EditorContext, () => new RectShape { FilterEffect = { Value = other } }, MediaTime.FromSeconds(1), MediaTime.FromSeconds(3), layer: 5);
        Animate(rise.Y, (0.2, 100), (1.2, 0));
        await ChartAsync(panel, shown => shown?.Rows.Count == 4);
        ((FilterEffectGroup)DelayOf(panel).Effect.Value!).Children.Clear();
        DelayOf(panel).Effect.Expression = Expression.CreateReference<FilterEffect>(other.Id.Value);
        DelayChart chart = await ChartAsync(panel, shown => shown?.Length > 0.9);
        Assert.That((chart.Rows.Count, chart.First), Is.EqualTo((4, 1.2)));
    }

    [AvaloniaTest]
    public async Task The_bars_follow_a_keyframe_that_is_removed_or_added()
    {
        using Panel_ panel = await OpenDelayAsync("ABCD");
        await ChartAsync(panel, shown => shown is not null);
        var rise = (TranslateTransform)((TransformEffect)((FilterEffectGroup)DelayOf(panel).Effect.Value!).Children[0]).Transform.Value!;
        IKeyFrameAnimation animation = rise.Y.GetKeyFrameAnimation()!;
        IKeyFrame last = animation.KeyFrames[1];
        animation.KeyFrames.Remove(last);
        Assert.That((await ChartAsync(panel, shown => shown?.Length != 0.5)).Length, Is.Zero);

        animation.KeyFrames.Add(last, out _);
        Assert.That((await ChartAsync(panel, shown => shown?.Length > 0)).Length, Is.EqualTo(0.5).Within(1e-6));
    }

    [AvaloniaTest]
    public async Task A_drag_on_the_chart_moves_the_bar_with_the_pointer_and_is_one_step_of_the_history()
    {
        using Panel_ panel = await OpenDelayAsync("ABCD");
        DelayAnimationEffect delay = DelayOf(panel);
        await ChartAsync(panel, shown => shown?.Rows.Count == 4);
        await panel.RestAsync();
        DelayChartControl bars = panel.View.GetVisualDescendants().OfType<DelayChartControl>().Single();
        Point pressed = bars.BarOf(3).Center;
        double left = bars.BarOf(3).X;
        panel.Window.MouseDown(bars.TranslatePoint(pressed, panel.Window)!.Value, MouseButton.Left);
        panel.Window.MouseMove(bars.TranslatePoint(pressed + new Point(30, 0), panel.Window)!.Value);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(delay.Delay.Value, Is.GreaterThan(100));
            Assert.That(bars.BarOf(3).X - left, Is.EqualTo(30).Within(1));
            Assert.That(bars.BarOf(1).X - bars.BarOf(0).X, Is.EqualTo((left + 30 - bars.BarOf(0).X) / 3).Within(1));
        });

        panel.Window.MouseUp(bars.TranslatePoint(pressed + new Point(30, 0), panel.Window)!.Value, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(panel.History.HasPendingOperations, Is.False);
        panel.History.Undo();
        Assert.That(delay.Delay.Value, Is.EqualTo(100));
    }

    [AvaloniaTest]
    public async Task A_delay_that_moves_nothing_has_no_chart()
    {
        using Panel_ panel = await OpenDelayAsync("ABCD");
        await ChartAsync(panel, shown => shown is not null);
        ((FilterEffectGroup)DelayOf(panel).Effect.Value!).Children.Clear();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return DelayViewModel(panel).Chart.Value is null;
        });
        Assert.That(panel.View.GetVisualDescendants().OfType<DelayChartControl>().Single().IsEffectivelyVisible, Is.False);
    }

    // A text whose characters rise 0.2 s after the start of its element for 0.5 s, each 100 ms after the one before.
    private static Task<Panel_> OpenDelayAsync(string text, double start = 0)
        => OpenDelayAsync(() => new TextBlock
        {
            Text = { Value = text },
            Size = { Value = 60 },
            SplitByCharacters = { Value = true },
        }, start);

    private static async Task<Panel_> OpenDelayAsync(Func<Drawable> create, double start = 0)
    {
        Panel_ panel = await Panel_.OpenAsync(() =>
        {
            Drawable drawable = create();
            drawable.FilterEffect.Value = new DelayAnimationEffect { Delay = { Value = 100 } };
            return drawable;
        }, start);
        var rise = new TranslateTransform();
        ((FilterEffectGroup)DelayOf(panel).Effect.Value!).Children.Add(new TransformEffect { Transform = { Value = rise } });
        Animate(rise.Y, (0.2, 100), (0.7, 0));
        panel.Clock.Seek(MediaTime.FromSeconds(start + 0.4));
        panel.History.Commit("test setup");
        ((FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
        return panel;
    }

    // The object of a group comes after the one that holds its input.
    private static DelayAnimationEffect DelayOf(Panel_ panel)
        => (DelayAnimationEffect)panel.Tab.DisplayedElement.Value!.Objects.OfType<Drawable>().Single().FilterEffect.Value!;

    private static DelayAnimationPropertiesViewModel DelayViewModel(Panel_ panel)
        => (DelayAnimationPropertiesViewModel)panel.View.GetVisualDescendants().OfType<DelayAnimationPropertiesEditor>().Single().DataContext!;

    // The preview draws the element before the chart learns of its parts.
    private static async Task<DelayChart> ChartAsync(Panel_ panel, Func<DelayChart?, bool> isShown)
    {
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return isShown(DelayViewModel(panel).Chart.Value);
        });
        return DelayViewModel(panel).Chart.Value!;
    }
}
