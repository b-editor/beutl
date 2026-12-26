using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// A folded group shows as its bar alone, with the time that its content has beside it.
public sealed partial class TimelineGroupTests
{
    // The bar of a folded group with one line for its content.
    private const double FoldedHeight = RowHeight + 14;

    // With the content "second" from 2 to 6 seconds, two of them after the group.
    private static async Task<TimelineTestHost> CreateLongAsync()
    {
        TimelineTestHost host = await CreateAsync();
        Find(host, "second").Length.Value = MediaTime.FromSeconds(4);
        host.Model.EditorContext.GetRequiredService<HistoryManager>().Commit("Setup");
        HeadlessTestHelpers.Render(4);
        return host;
    }

    private static void ClickChevron(TimelineTestHost host) =>
        HeadlessTestHelpers.Click(Part<Button>(View(host, "group"), "foldButton"), move: true);

    private static void ToggleFold(TimelineTestHost host)
    {
        ClickChevron(host);
        FrameClock.SkipMotion(host.Window);
        HeadlessTestHelpers.Render(4);
    }

    private static double[] Heights(TimelineTestHost host) =>
        [.. host.Model.LayerHeaders.Take(6).Select(header => header.Height.Value)];

    // The names of the elements that show, in order.
    private static string Shown(TimelineTestHost host) =>
        string.Join(
            " ",
            host.View.GetVisualDescendants()
                .OfType<ElementView>()
                .Where(view => view.IsEffectivelyVisible)
                .Select(view => ((ElementViewModel)view.DataContext!).Model.Name.Value)
                .Order()
        );

    private static string? HitTest(TimelineTestHost host, double seconds, double y)
    {
        AvaPoint point = host
            .Timeline.TranslatePoint(new AvaPoint(MediaTime.FromSeconds(seconds).TimeToPixel(1), y), host.Window)!
            .Value;
        return (
            (host.Window.InputHitTest(point) as Visual)?.FindAncestorOfType<ElementView>(includeSelf: true)?.DataContext
            as ElementViewModel
        )
            ?.Model
            .Name
            .Value;
    }

    private static void Release(TimelineTestHost host, AvaPoint at)
    {
        host.Window.MouseUp(at, MouseButton.Left);
        HeadlessTestHelpers.Settle();
        FrameClock.SkipMotion(host.Window);
        HeadlessTestHelpers.Render(4);
    }

    [AvaloniaTest]
    public async Task The_chevron_folds_the_group_and_its_rows_close_up()
    {
        using TimelineTestHost host = await CreateAsync();
        int undoCount = host.Model.EditorContext.GetRequiredService<HistoryManager>().UndoCount;
        Button chevron = Part<Button>(View(host, "group"), "foldButton");
        FoldedGroupMiniature miniature = Part<FoldedGroupMiniature>(View(host, "group"), "miniature");
        Assert.Multiple(() =>
        {
            Assert.That(Part<Control>(View(host, "other"), "foldButton").IsVisible, Is.False, "only a group folds");
            Assert.That(ToolTip.GetTip(chevron), Is.EqualTo(Strings.Group_Fold));
            Assert.That(miniature.IsVisible, Is.False);
        });

        ToggleFold(host);
        HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineGroupTests), "folded");
        Assert.Multiple(() =>
        {
            Assert.That(Heights(host), Is.EqualTo(new[] { RowHeight, FoldedHeight, 0, 0, RowHeight, RowHeight }));
            Assert.That(Shown(host), Is.EqualTo("group other"));
            Assert.That(View(host, "group").Bounds.Height, Is.EqualTo(FoldedHeight));
            Assert.That(View(host, "other").Bounds.Top, Is.EqualTo((2 * RowHeight) + FoldedHeight));
            Assert.That(host.View.GetVisualDescendants().OfType<ElementScopeView>(), Is.Empty, "it has no box");
            Assert.That(
                host.View.GetVisualDescendants()
                    .OfType<LayerHeader>()
                    .Where(header => header.IsVisible)
                    .Select(header => ((LayerHeaderViewModel)header.DataContext!).Number)
                    .Take(4),
                Is.EqualTo(new[] { 0, 1, 4, 5 })
            );
            Assert.That(ToolTip.GetTip(chevron), Is.EqualTo(Strings.Group_Unfold));
            Assert.That(miniature.IsVisible, Is.True);
            Assert.That(
                miniature.Fold!.Stripes.Select(stripe =>
                    (stripe.Element.Name.Value, Math.Round(stripe.Start, 2), Math.Round(stripe.End, 2))
                ),
                Is.EqualTo(new[] { ("first", 0, 1), ("second", 0.33, 0.67) })
            );
            Assert.That(host.Model.LayerHeaders.Any(header => header.IsInGroup.Value), Is.False);
        });

        ToggleFold(host);
        Assert.Multiple(() =>
        {
            Assert.That(Heights(host), Is.All.EqualTo(RowHeight));
            Assert.That(Shown(host), Is.EqualTo("first group other second"));
            Assert.That(Box(host).Height, Is.EqualTo(3 * RowHeight));
            Assert.That(
                host.Model.EditorContext.GetRequiredService<HistoryManager>().UndoCount,
                Is.EqualTo(undoCount),
                "it changes no project"
            );
        });
    }

    [AvaloniaTest]
    public async Task What_lasts_longer_than_a_folded_group_shows_beside_its_bar()
    {
        using TimelineTestHost host = await CreateLongAsync();
        ToggleFold(host);
        ElementView part = View(host, "second");
        double second = MediaTime.FromSeconds(1).TimeToPixel(1);
        const double Line = (2 * RowHeight) + 5;
        Assert.Multiple(() =>
        {
            Assert.That(Shown(host), Is.EqualTo("group other second"));
            Assert.That((part.Margin.Top, part.Height), Is.EqualTo(((2 * RowHeight) - 2, 16.0)));
            Assert.That(part.border.Clip!.Bounds.Left, Is.EqualTo(2 * second).Within(0.01));
            Assert.That(part.border.Clip!.Bounds.Right, Is.EqualTo(4 * second).Within(0.01));
            Assert.That(
                ToolTip.GetTip(Part<Control>(part, "timeOutsideHatching")),
                Is.EqualTo(
                    string.Format(
                        Strings.Group_LastsLonger,
                        "second",
                        ElementKind.FormatLength(MediaTime.FromSeconds(2), "0.0")
                    )
                        + "\n"
                        + Strings.Group_NothingAppliesOutside
                )
            );
            Assert.That(HitTest(host, 3, Line), Is.EqualTo("group"), "the bar covers the rest of it");
            Assert.That(HitTest(host, 5, Line), Is.EqualTo("second"));
        });

        Find(host, "second").Name.Value = "renamed";
        Assert.That(ToolTip.GetTip(Part<Control>(part, "timeOutsideHatching")), Does.Contain("renamed"));

        HeadlessTestHelpers.Click(part.border, new AvaPoint(3 * second, 6), move: true);
        Assert.That(
            host.Model.SelectedElements.Select(element => element.Model.Name.Value),
            Is.EqualTo(new[] { "renamed" })
        );
    }

    [AvaloniaTest]
    public async Task Folding_selects_the_group_in_place_of_what_it_hides()
    {
        using TimelineTestHost host = await CreateLongAsync();
        string Selected() =>
            string.Join(" ", host.Model.SelectedElements.Select(element => element.Model.Name.Value).Order());
        void Select(params string[] names)
        {
            host.Model.ClearSelected();
            foreach (string name in names)
                host.Model.SelectElement(host.Model.GetViewModelFor(Find(host, name))!);
        }

        Select("second");
        host.Model.ToggleFold(Find(host, "group"));
        Assert.That(Selected(), Is.EqualTo("second"), "it still shows beside the bar");

        host.Model.ToggleFold(Find(host, "group"));
        Select("first", "second", "other");
        host.Model.ToggleFold(Find(host, "group"));
        Assert.That(Selected(), Is.EqualTo("group other second"));
    }

    [AvaloniaTest]
    public async Task The_timeline_keeps_which_groups_are_folded()
    {
        using TimelineTestHost host = await CreateAsync();
        ToggleFold(host);
        var state = new JsonObject();
        host.Model.WriteToJson(state);
        ToggleFold(host);
        Assert.That(Heights(host)[2], Is.EqualTo(RowHeight));

        host.Model.ReadFromJson(state);
        HeadlessTestHelpers.Render(4);
        Assert.That(Heights(host)[2], Is.Zero);
        Assert.That(Shown(host), Is.EqualTo("group other"));
    }

    [AvaloniaTest]
    public async Task The_rows_and_the_elements_move_together_and_can_turn_back()
    {
        using TimelineTestHost host = await CreateLongAsync();
        using (var clock = new FrameClock(host.Window))
        {
            ClickChevron(host);
            clock.NextFrame();
            clock.NextFrame();
            clock.NextFrame();
            double height = Heights(host)[2];
            double opacity = View(host, "first").Opacity;
            double top = View(host, "second").Margin.Top;
            Assert.Multiple(() =>
            {
                Assert.That(height, Is.GreaterThan(0).And.LessThan(RowHeight));
                Assert.That(opacity, Is.GreaterThan(0).And.LessThan(1));
                Assert.That(host.Model.LayerHeaders[2].Opacity.Value, Is.EqualTo(opacity));
                Assert.That(
                    View(host, "other").Margin.Top,
                    Is.EqualTo(host.Model.CalculateLayerTop(5)),
                    "the rows below follow"
                );
                Assert.That(
                    top,
                    Is.GreaterThan((2 * RowHeight) - 2).And.LessThan(3 * RowHeight),
                    "on its way from its row to the bar"
                );
            });

            ClickChevron(host);
            Assert.That(Heights(host)[2], Is.EqualTo(height).Within(0.001));
            Assert.That(View(host, "second").Margin.Top, Is.EqualTo(top).Within(0.001));
            clock.NextFrame();
            clock.NextFrame();
            clock.NextFrame();
            Assert.That(Heights(host)[2], Is.GreaterThan(height).And.LessThan(RowHeight));
            Assert.That(View(host, "first").Opacity, Is.GreaterThan(opacity).And.LessThan(1));

            clock.Advance(TimeSpan.FromMilliseconds(500));
        }

        HeadlessTestHelpers.Render(4);
        Assert.That(Heights(host), Is.All.EqualTo(RowHeight));
        Assert.That(View(host, "first").Opacity, Is.EqualTo(1));
        Assert.That(View(host, "second").Margin.Top, Is.EqualTo(3 * RowHeight));
    }

    [AvaloniaTest]
    public async Task With_reduced_motion_a_group_folds_at_once()
    {
        var reduceMotion = TestShell.Configuration.ViewConfig.ReduceMotion;
        bool before = reduceMotion.Value;
        reduceMotion.Value = true;
        try
        {
            using TimelineTestHost host = await CreateAsync();
            ControlConfiguration.SetConfiguration(host.Window, TestShell.Configuration);
            host.Model.ToggleFold(Find(host, "group"));
            Assert.That(Heights(host), Is.EqualTo(new[] { RowHeight, FoldedHeight, 0, 0, RowHeight, RowHeight }));
        }
        finally
        {
            reduceMotion.Value = before;
        }
    }

    [AvaloniaTest]
    public async Task An_element_dropped_on_the_bar_of_a_folded_group_goes_into_it()
    {
        using TimelineTestHost host = await CreateAsync();
        HistoryManager history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        int undoCount = history.UndoCount;
        ToggleFold(host);

        AvaPoint at = Drag(host, "other", -0.5, -2);
        Assert.That(Hint(host), Is.EqualTo(string.Format(Strings.Group_PutInto, "group")));
        Assert.That(RowsOf(host), Is.EqualTo(2));

        Release(host, at);
        Assert.Multiple(() =>
        {
            Assert.That(Hint(host), Is.Null);
            Assert.That(
                (RowsOf(host), Find(host, "other").ZIndex.Value, Find(host, "other").Start.Value.ToSeconds()),
                Is.EqualTo((3, 4, 1.5))
            );
            Assert.That(Shown(host), Is.EqualTo("group"));
            Assert.That(Heights(host), Is.EqualTo(new[] { RowHeight, FoldedHeight, 0, 0, 0, RowHeight }));
            Assert.That(history.UndoCount, Is.EqualTo(undoCount + 1));
        });

        history.Undo();
        HeadlessTestHelpers.Render(4);
        Assert.That((RowsOf(host), Find(host, "other").ZIndex.Value), Is.EqualTo((2, 5)));
        Assert.That(View(host, "other").Margin.Top, Is.EqualTo((2 * RowHeight) + FoldedHeight));
    }

    [AvaloniaTest]
    public async Task An_item_of_the_library_dropped_on_the_bar_goes_into_the_group()
    {
        using TimelineTestHost host = await CreateAsync();
        ToggleFold(host);
        using var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(EllipseShape))));
        var at = new AvaPoint(MediaTime.FromSeconds(2).TimeToPixel(1), (2 * RowHeight) + 5);
        host.Timeline.RaiseEvent(
            new DragEventArgs(DragDrop.DragOverEvent, transfer, host.Timeline, at, KeyModifiers.None)
        );
        HeadlessTestHelpers.Render(3);
        Assert.That(Hint(host), Is.EqualTo(string.Format(Strings.Group_PutInto, "group")));

        host.Timeline.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, host.Timeline, at, KeyModifiers.None));
        Element? Added() => host.Scene.Children.FirstOrDefault(element => element.Objects.OfType<EllipseShape>().Any());
        await HeadlessTestHelpers.WaitUntilAsync(() => Added() is not null);
        HeadlessTestHelpers.Render(4);
        Assert.That((RowsOf(host), Added()!.ZIndex.Value, Added()!.Start.Value.ToSeconds()), Is.EqualTo((3, 4, 2)));
        Assert.That(
            host.Model.GetViewModelFor(Added()!)!.Tail.Value?.Group,
            Is.SameAs(Find(host, "group")),
            "it lasts longer than the group"
        );
    }

    [AvaloniaTest]
    public async Task What_is_dropped_before_the_bar_does_not_go_into_the_group()
    {
        using TimelineTestHost host = await CreateAsync();
        ToggleFold(host);
        using var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(EllipseShape))));
        // The new element would reach the bar, but the pointer is not on it.
        var at = new AvaPoint(MediaTime.FromSeconds(0.5).TimeToPixel(1), (2 * RowHeight) + 5);
        host.Timeline.RaiseEvent(
            new DragEventArgs(DragDrop.DragOverEvent, transfer, host.Timeline, at, KeyModifiers.None)
        );
        HeadlessTestHelpers.Render(3);
        Assert.That(Hint(host), Is.Null);

        host.Timeline.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, host.Timeline, at, KeyModifiers.None));
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            host.Scene.Children.Any(element => element.Objects.OfType<EllipseShape>().Any())
        );
        HeadlessTestHelpers.Render(4);
        Assert.That(
            host.Model.Folding.Hidden.Select(element => element.Name.Value).Order(),
            Is.EqualTo(new[] { "first", "second" })
        );
    }

    [AvaloniaTest]
    public async Task A_part_beside_the_bar_shows_however_far_below_its_own_row_is()
    {
        using TimelineTestHost host = await CreateAsync(rows: 40);
        // The rows of the group hold others later on, so they stay, and the last one is far out of sight.
        for (int row = 4; row < 41; row++)
            Add(host, $"later{row}", row, 10, 11);
        Add(host, "far", 41, 2, 7);
        HeadlessTestHelpers.Render(4);
        Assert.That(host.Model.FindViewModelFor(Find(host, "far")), Is.Null);

        ToggleFold(host);
        Assert.That(Shown(host).Split(' '), Does.Contain("far"));
        Assert.That(View(host, "far").Margin.Top, Is.EqualTo((2 * RowHeight) - 2));
    }

    [AvaloniaTest]
    public async Task The_stripes_follow_the_colors_of_the_elements()
    {
        using TimelineTestHost host = await CreateAsync();
        ToggleFold(host);
        FoldedGroupMiniature miniature = Part<FoldedGroupMiniature>(View(host, "group"), "miniature");
        AvaPoint stripe = miniature
            .TranslatePoint(new AvaPoint(miniature.Bounds.Width / 2, miniature.Top + 1), host.Window)!
            .Value;
        Assert.That(Color(), Is.Not.EqualTo((255, 0, 0)));

        Find(host, "first").AccentColor.Value = Beutl.Media.Colors.Red;
        HeadlessTestHelpers.Render(2);
        Assert.That(Color(), Is.EqualTo((255, 0, 0)));

        (int R, int G, int B) Color()
        {
            using WriteableBitmap frame = host.Window.CaptureRenderedFrame()!;
            return HeadlessTestHelpers.ReadPixel(frame, PixelPoint.FromPoint(stripe, 1));
        }
    }

    [AvaloniaTest]
    public async Task A_part_beside_the_bar_stays_in_the_group_along_it_and_leaves_it_below()
    {
        using TimelineTestHost host = await CreateLongAsync();
        ToggleFold(host);
        ElementViewModel second = host.Model.GetViewModelFor(Find(host, "second"))!;

        AvaPoint at = Drag(host, "second", 1, 0, at: 5);
        Assert.That(second.IsTail.Value, Is.False, "the whole element shows during the drag");
        Assert.That(View(host, "second").border.Clip, Is.Null);
        Release(host, at);
        Assert.Multiple(() =>
        {
            Assert.That(
                (RowsOf(host), Find(host, "second").ZIndex.Value, Find(host, "second").Start.Value.ToSeconds()),
                Is.EqualTo((2, 3, 3))
            );
            Assert.That(second.IsTail.Value, Is.True);
            Assert.That(View(host, "second").Margin.Top, Is.EqualTo((2 * RowHeight) - 2));
        });

        at = Drag(host, "second", 0, 1, at: 6);
        Assert.That(Hint(host), Is.EqualTo(string.Format(Strings.Group_TakeOutOf, "group")));
        Release(host, at);
        Assert.Multiple(() =>
        {
            Assert.That((RowsOf(host), Find(host, "second").ZIndex.Value), Is.EqualTo((1, 4)));
            Assert.That(second.IsTail.Value, Is.False);
            Assert.That(View(host, "second").Bounds.Height, Is.EqualTo(RowHeight));
        });
    }

    [AvaloniaTest]
    public async Task A_selection_reaches_to_a_part_beside_the_bar()
    {
        using TimelineTestHost host = await CreateLongAsync();
        ToggleFold(host);
        host.Model.SelectSingleElement(Find(host, "other"));
        host.Model.ExtendSelectionTo(Find(host, "second"), additive: false);
        Assert.That(
            host.Model.SelectedElements.Select(element => element.Model.Name.Value).Order(),
            Is.EqualTo(new[] { "group", "other", "second" })
        );
    }

    [AvaloniaTest]
    public async Task On_high_rows_a_part_beside_the_bar_stays_in_the_group_along_it_too()
    {
        using TimelineTestHost host = await CreateLongAsync();
        EditorConfig config = host.Model.EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig;
        config.TimelineLayerSize.Value = TimelineLayerSize.Large;
        try
        {
            HeadlessTestHelpers.Render(4);
            ToggleFold(host);
            AvaPoint at = Drag(host, "second", 1, 0, at: 5);
            Assert.That(Hint(host), Is.Null);
            Release(host, at);
            Assert.That(
                (RowsOf(host), Find(host, "second").ZIndex.Value, Find(host, "second").Start.Value.ToSeconds()),
                Is.EqualTo((2, 3, 3))
            );
        }
        finally
        {
            config.TimelineLayerSize.Value = TimelineLayerSize.Small;
        }
    }

    [AvaloniaTest]
    public async Task The_bar_takes_what_shows_beside_it_along()
    {
        using TimelineTestHost host = await CreateLongAsync();
        ToggleFold(host);
        ElementView part = View(host, "second");
        AvaPoint at = Drag(host, "group", 1, 2);
        Assert.Multiple(() =>
        {
            Assert.That(part.border.Clip, Is.Not.Null, "no more of it shows than before");
            Assert.That(part.Margin.Top - View(host, "group").Margin.Top, Is.EqualTo(RowHeight - 2).Within(0.001));
        });

        host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Release(host, at);
        Assert.That(part.Margin.Top, Is.EqualTo((2 * RowHeight) - 2));

        // The header of its row does the same, and the hidden rows go along.
        LayerHeader header = host
            .View.GetVisualDescendants()
            .OfType<LayerHeader>()
            .First(item => item.DataContext is LayerHeaderViewModel { Number: 1 });
        Border handle = header.FindControl<Border>("border")!;
        AvaPoint from = handle.TranslatePoint(new AvaPoint(handle.Bounds.Width / 2, 10), host.Window)!.Value;
        TimelineTestHost.WaitForHitTest(host.Window, handle, from);
        host.Window.MouseMove(from);
        host.Window.MouseDown(from, MouseButton.Left);
        AvaPoint to = from + new AvaPoint(0, FoldedHeight);
        host.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        Assert.That(part.Margin.Top - View(host, "group").Margin.Top, Is.EqualTo(RowHeight - 2).Within(0.001));
        Release(host, to);
        Assert.That(
            new[] { "group", "first", "second", "other" }.Select(name => Find(host, name).ZIndex.Value),
            Is.EqualTo(new[] { 2, 3, 4, 5 })
        );
        Assert.That(Heights(host), Is.EqualTo(new[] { RowHeight, RowHeight, FoldedHeight, 0, 0, RowHeight }));
    }

    [AvaloniaTest]
    public async Task A_selection_rectangle_takes_what_shows()
    {
        using TimelineTestHost host = await CreateLongAsync();
        ToggleFold(host);
        string Select(double start, double end, double top, double bottom)
        {
            host.Model.ClearSelected();
            AvaPoint from = host
                .Timeline.TranslatePoint(new AvaPoint(MediaTime.FromSeconds(start).TimeToPixel(1), top), host.Window)!
                .Value;
            AvaPoint to = host
                .Timeline.TranslatePoint(new AvaPoint(MediaTime.FromSeconds(end).TimeToPixel(1), bottom), host.Window)!
                .Value;
            RawInputModifiers modifier = TimelineTestHost.CommandModifier;
            host.Window.MouseMove(from, modifier);
            host.Window.MouseDown(from, MouseButton.Left, modifier);
            host.Window.MouseMove(from + ((to - from) / 2), modifier | RawInputModifiers.LeftMouseButton);
            host.Window.MouseMove(to, modifier | RawInputModifiers.LeftMouseButton);
            host.Window.MouseUp(to, MouseButton.Left, modifier);
            HeadlessTestHelpers.Render(2);
            return string.Join(" ", host.Model.SelectedElements.Select(element => element.Model.Name.Value).Order());
        }

        Assert.That(Select(0.5, 3.5, 5, 45), Is.EqualTo("group"), "not what is in its bar");
        Assert.That(Select(6.5, 5, 5, 60), Is.EqualTo("second"));
        Assert.That(Select(6.5, 5, 5, 45), Is.Empty, "it is lower on the row of the bar");

        // Now "first" shows beside the bar too, above "second".
        Find(host, "first").Length.Value = MediaTime.FromSeconds(5);
        HeadlessTestHelpers.Render(4);
        Assert.That(Select(6.5, 5, 5, 60), Is.EqualTo("first"));
        Assert.That(Select(6.5, 5, 5, 75), Is.EqualTo("first second"));
    }

    private static InlineAnimationLayer OpenAnimation(TimelineTestHost host, string name)
    {
        Drawable content = Find(host, name).Objects.OfType<Drawable>().Single();
        content.Opacity.SetKeyFrameAnimation(
            new KeyFrameAnimation<float> { KeyFrames = { new KeyFrame<float> { Value = { Value = 100 } } } }
        );
        host.Model.AttachInline(
            new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)content.Opacity, content),
            Find(host, name)
        );
        HeadlessTestHelpers.Settle();
        FrameClock.SkipMotion(host.Window);
        HeadlessTestHelpers.Render(4);
        return host
            .View.GetVisualDescendants()
            .OfType<InlineAnimationLayer>()
            .Single(layer => ((InlineAnimationLayerViewModel)layer.DataContext!).Element.Model == Find(host, name));
    }

    [AvaloniaTest]
    public async Task The_animation_row_of_a_part_beside_the_bar_stays_on_the_row_of_its_element()
    {
        using TimelineTestHost host = await CreateAsync();
        Find(host, "first").Length.Value = MediaTime.FromSeconds(5);
        // This one keeps the row there.
        Add(host, "later", 2, 8, 9);
        InlineAnimationLayer row = OpenAnimation(host, "first");
        ToggleFold(host);
        Assert.That(View(host, "first").Margin.Top, Is.EqualTo((2 * RowHeight) - 2));
        Assert.That(row.Bounds.Top, Is.EqualTo(host.Model.CalculateLayerTop(2) + RowHeight));
    }

    [AvaloniaTest]
    public async Task The_animation_rows_go_with_their_row()
    {
        using TimelineTestHost host = await CreateAsync();
        InlineAnimationLayer ofGroup = OpenAnimation(host, "group");
        InlineAnimationLayer ofFirst = OpenAnimation(host, "first");
        Assert.That(
            Heights(host),
            Is.EqualTo(new[] { RowHeight, 2 * RowHeight, 2 * RowHeight, RowHeight, RowHeight, RowHeight })
        );
        Assert.That((ofGroup.Bounds.Top, ofFirst.Bounds.Top), Is.EqualTo((2 * RowHeight, 4 * RowHeight)));

        ToggleFold(host);
        Assert.Multiple(() =>
        {
            Assert.That(
                Heights(host),
                Is.EqualTo(new[] { RowHeight, FoldedHeight + RowHeight, 0, 0, RowHeight, RowHeight })
            );
            Assert.That(ofGroup.Bounds.Top, Is.EqualTo(RowHeight + FoldedHeight), "below the bar");
            Assert.That(ofFirst.IsVisible, Is.False);
        });

        ToggleFold(host);
        Assert.That(
            (ofGroup.Bounds.Top, ofFirst.Bounds.Top, ofFirst.IsVisible),
            Is.EqualTo((2 * RowHeight, 4 * RowHeight, true))
        );
    }

    [AvaloniaTest]
    public async Task A_copy_of_a_folded_group_is_folded()
    {
        using TimelineTestHost host = await CreateAsync();
        ToggleFold(host);
        HistoryManager history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        Element[] source = [Find(host, "group"), Find(host, "first"), Find(host, "second")];
        Assert.That(
            host.Model.EditorContext.GetRequiredService<IElementDuplicateService>()
                .DuplicateAtPosition(host.Scene, source, MediaTime.FromSeconds(8), 1),
            Is.True
        );
        HeadlessTestHelpers.Render(4);
        Element copy = host.Scene.Children.Single(element => element.Name.Value == "group" && element != source[0]);
        Assert.That(host.Model.IsFolded(copy), Is.True);
        Assert.That(Heights(host)[2], Is.Zero);

        // One that was opened since stays open when a redo brings it back.
        host.Model.ToggleFold(copy);
        history.Undo();
        history.Redo();
        Assert.That(host.Scene.Children, Does.Contain(copy));
        Assert.That(host.Model.IsFolded(copy), Is.False);
    }
}
