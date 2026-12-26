using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Xaml.Interactivity;
using Beutl.Controls;
using Beutl.Controls.Behaviors;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class ImplicitMotionTests
{
    // Long enough that a box drawn just after a move is still near where it started, even on a loaded machine.
    private static readonly TimeSpan s_slow = TimeSpan.FromSeconds(10);

    // In a white window's column: a spacer, a red box that moves, and a blue box below it that does not, offset to the
    // right. The blue box's top is the spacer's height plus 20.
    private sealed class Scene : IDisposable
    {
        public Scene()
        {
            Moving = Box(Brushes.Red, 0);
            ImplicitMotion.SetDuration(Moving, s_slow);
            ImplicitMotion.SetAnimatesOffset(Moving, true);
            Panel = new StackPanel { Children = { Spacer, Moving, Box(Brushes.Blue, 40) } };
            Window = new Window
            {
                Content = Panel,
                Width = 100,
                Height = 200,
                Background = Brushes.White,
            };
            Window.Show();
        }

        public Border Spacer { get; } = new() { Height = 20 };

        public Border Moving { get; }

        public StackPanel Panel { get; }

        public Window Window { get; }

        // Where the red box and the blue box are drawn in a new frame: the top row of each, or -1.
        public (int Red, int Blue) Draw() => Draw(Window);

        // Where a red box at the left and a blue box 40 to the right are drawn in a new frame of the window.
        public static (int Red, int Blue) Draw(Window window)
        {
            HeadlessTestHelpers.Render();
            using WriteableBitmap frame = window.CaptureRenderedFrame()
                ?? throw new InvalidOperationException("The window has not rendered a frame.");
            return (Top(frame, 10, IsRed), Top(frame, 50, IsBlue));
        }

        // Where the red box is drawn in a new frame of the window: its top row, or -1.
        public static int DrawRed(Window window)
        {
            HeadlessTestHelpers.Render();
            using WriteableBitmap frame = window.CaptureRenderedFrame()
                ?? throw new InvalidOperationException("The window has not rendered a frame.");
            return Top(frame, 10, IsRed);
        }

        public Task UntilMoving(Visual visual)
        {
            return HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return ImplicitMotion.IsActive(visual);
                },
                message: "The box did not start moving with its layout."
            );
        }

        public void Dispose() => Window.Close();

        public static Border Box(IBrush brush, double left) =>
            new()
            {
                Width = 20,
                Height = 20,
                Margin = new Thickness(left, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = brush,
            };

        private static bool IsRed((int R, int G, int B) c) => c.R > 200 && c.G < 60 && c.B < 60;

        private static bool IsBlue((int R, int G, int B) c) => c.B > 200 && c.R < 60 && c.G < 60;

        private static int Top(WriteableBitmap frame, int x, Func<(int R, int G, int B), bool> match)
        {
            for (int y = 0; y < frame.PixelSize.Height; y++)
            {
                if (match(HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(x, y))))
                    return y;
            }

            return -1;
        }
    }

    // A column in a scroll viewer 100 tall: a spacer, a red box, a gap that can close and a blue box below it that
    // moves with its layout, offset to the right. At the end of the column the red box is at the top of the viewport
    // and the blue box 80 below it; closing the gap clamps the offset from 60 to 20.
    private sealed class ClampScene : IDisposable
    {
        public ClampScene(bool rowsMove = true)
        {
            if (rowsMove)
            {
                ImplicitMotion.SetDuration(Below, s_slow);
                ImplicitMotion.SetAnimatesOffset(Below, true);
            }

            Viewer = new ScrollViewer
            {
                Height = 100,
                VerticalAlignment = VerticalAlignment.Top,
                Content = new StackPanel
                {
                    Children =
                    {
                        new Border { Height = 60 },
                        Scene.Box(Brushes.Red, 0),
                        Gap,
                        Below,
                    },
                },
            };
            ImplicitMotion.SetDuration(Viewer, s_slow);
            ImplicitMotion.SetAnimatesClamps(Viewer, true);
            Window = new Window
            {
                Content = Viewer,
                Width = 100,
                Height = 200,
                Background = Brushes.White,
            };
            Window.Show();
        }

        public Border Gap { get; } = new() { Height = 60 };

        public Border Below { get; } = Scene.Box(Brushes.Blue, 40);

        public ScrollViewer Viewer { get; }

        public Window Window { get; }

        public async Task ScrollToTheEnd()
        {
            HeadlessTestHelpers.Render();
            Viewer.Offset = new Vector(0, 60);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return ImplicitMotion.GetAnimatesOffset(Below) == ImplicitMotion.IsActive(Below);
                },
                message: "The blue box did not start moving with its layout."
            );
            Assert.That(Scene.Draw(Window), Is.EqualTo((0, 80)));
        }

        public void Dispose() => Window.Close();
    }

    // Closing the gap at the end clamps the offset. The content comes down as far as the blue box moves up within it,
    // so the blue box stays where it is on screen while the red box above the gap comes down, instead of the whole
    // column jumping down and the blue box sliding back up.
    [AvaloniaTest]
    public async Task A_clamp_brings_the_content_down_while_the_box_below_stays()
    {
        using var scene = new ClampScene();
        await scene.ScrollToTheEnd();

        scene.Gap.Height = 20;
        (int red, int blue) = Scene.Draw(scene.Window);
        Assert.Multiple(() =>
        {
            Assert.That(scene.Viewer.Offset.Y, Is.EqualTo(20), "The offset did not clamp.");
            Assert.That(red, Is.InRange(0, 19), "The content jumped to the clamped offset.");
            Assert.That(blue, Is.InRange(79, 81), "The box below the gap moved on screen.");
        });
    }

    // A clamp laid out outside a frame (by a forced layout pass, say) moves once the compositor takes it.
    [AvaloniaTest]
    public async Task A_clamp_laid_out_outside_a_frame_still_moves()
    {
        using var scene = new ClampScene();
        await scene.ScrollToTheEnd();

        scene.Gap.Height = 20;
        scene.Viewer.UpdateLayout();
        (int red, int blue) = Scene.Draw(scene.Window);
        Assert.Multiple(() =>
        {
            Assert.That(red, Is.InRange(0, 19), "The content jumped to the clamped offset.");
            Assert.That(blue, Is.InRange(79, 81), "The box below the gap moved on screen.");
        });
    }

    // Only the clamp moves: scrolling right after it, even before the compositor has taken it, a clamp that a growing
    // viewport causes, a clamp in content whose rows are not moving and a clamp with the option turned off all move
    // the content at once.
    [AvaloniaTest]
    [TestCase("scroll")]
    [TestCase("scroll before the frame")]
    [TestCase("resize")]
    [TestCase("still rows")]
    [TestCase("off")]
    public async Task Other_offset_changes_move_the_content_at_once(string change)
    {
        using var scene = new ClampScene(rowsMove: change != "still rows");
        await scene.ScrollToTheEnd();

        switch (change)
        {
            case "scroll":
                scene.Gap.Height = 20;
                Assert.That(Scene.Draw(scene.Window).Red, Is.InRange(0, 19), "The clamp did not move.");
                scene.Viewer.Offset = default;
                Assert.That(Scene.Draw(scene.Window).Red, Is.EqualTo(60), "The scroll after the clamp moved.");
                break;
            case "scroll before the frame":
                scene.Gap.Height = 20;
                scene.Viewer.UpdateLayout();
                scene.Viewer.Offset = default;
                Assert.That(Scene.Draw(scene.Window).Red, Is.EqualTo(60), "The scroll joined the clamp's move.");
                break;
            case "off":
                ImplicitMotion.SetAnimatesClamps(scene.Viewer, false);
                scene.Gap.Height = 20;
                Assert.That(Scene.Draw(scene.Window).Red, Is.EqualTo(40), "The clamp moved with the option off.");
                break;
            case "resize":
                scene.Viewer.Height = 140;
                Assert.That(Scene.Draw(scene.Window).Red, Is.EqualTo(40), "The clamp of a growing viewport moved.");
                break;
            default:
                scene.Gap.Height = 20;
                Assert.That(Scene.Draw(scene.Window).Red, Is.EqualTo(40), "The clamp moved with no rows moving.");
                break;
        }
    }

    [AvaloniaTest]
    public async Task A_box_that_layout_moves_is_drawn_from_where_it_was()
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);
        Assert.That(scene.Draw(), Is.EqualTo((20, 40)));

        scene.Spacer.Height = 60;
        (int red, int blue) = scene.Draw();

        // The blue box shows the frame has the new layout; the red one has barely left its old place.
        Assert.That(blue, Is.EqualTo(80));
        Assert.That(red, Is.InRange(20, 39));
    }

    // A resize gives the box a new width along with the move it causes (text above it that wraps anew): it goes straight
    // to its place like that text, and moves again once its width stays.
    [AvaloniaTest]
    public async Task A_box_that_a_resize_moves_goes_straight_to_its_place()
    {
        using var scene = new Scene();
        scene.Moving.Width = double.NaN;
        scene.Moving.HorizontalAlignment = HorizontalAlignment.Stretch;
        await scene.UntilMoving(scene.Moving);
        Assert.That(scene.Draw(), Is.EqualTo((20, 40)));

        scene.Window.Width = 140;
        scene.Spacer.Height = 60;
        Assert.That(scene.Draw(), Is.EqualTo((60, 80)), "The box moved from its old place on a resize.");

        await scene.UntilMoving(scene.Moving);
        scene.Spacer.Height = 100;
        Assert.That(scene.Draw().Red, Is.InRange(60, 79), "The box no longer moves after the resize.");
    }

    // A width of its own, as a tab whose label shows has, comes with a move that no resize brought: it still moves.
    [AvaloniaTest]
    public async Task A_box_that_widens_as_it_moves_still_moves()
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);
        Assert.That(scene.Draw(), Is.EqualTo((20, 40)));

        scene.Moving.Width = 30;
        scene.Spacer.Height = 60;
        (int red, int blue) = scene.Draw();
        Assert.That(blue, Is.EqualTo(80));
        Assert.That(red, Is.InRange(20, 39), "The box that widened jumped to its new place.");
    }

    // Content wider than the viewport widens every row of a list, as a tree's rows when a node with a long name opens:
    // they still move.
    [AvaloniaTest]
    public async Task A_row_that_its_list_widens_still_moves()
    {
        using var scroller = new Scroller(ScrollBarVisibility.Auto);
        await scroller.UntilMoving();
        Assert.That(Scene.DrawRed(scroller.Window), Is.EqualTo(20));

        scroller.Wide.Width = 300;
        scroller.Spacer.Height = 60;
        Assert.That(
            Scene.DrawRed(scroller.Window),
            Is.InRange(20, 39),
            "The row that its list widened jumped to its new place."
        );
        Assert.That(scroller.Row.Bounds.Width, Is.EqualTo(300));
    }

    // A resized viewport widens the rows in the same pass as the content above them wraps anew and moves them: they go
    // straight to their place, and move again once their width stays.
    [AvaloniaTest]
    public async Task A_row_that_a_resized_viewport_moves_goes_straight_to_its_place()
    {
        using var scroller = new Scroller(ScrollBarVisibility.Disabled);
        // Three boxes to a line in the first width, four in the wider one.
        for (int i = 0; i < 4; i++)
            scroller.Wrap.Children.Add(new Border { Width = 30, Height = 20 });
        await scroller.UntilMoving();
        Assert.That(Scene.DrawRed(scroller.Window), Is.EqualTo(60));

        scroller.Window.Width = 140;
        Assert.That(Scene.DrawRed(scroller.Window), Is.EqualTo(40), "The row moved from its old place on a resize.");

        await scroller.UntilMoving();
        scroller.Wrap.Children.Add(new Border { Width = 30, Height = 20 });
        Assert.That(Scene.DrawRed(scroller.Window), Is.InRange(40, 59), "The row no longer moves after the resize.");
    }

    // A red row below a spacer and a wrapping panel and above a narrower box, in a scroll viewer.
    private sealed class Scroller : IDisposable
    {
        public Scroller(ScrollBarVisibility sideways)
        {
            ImplicitMotion.SetDuration(Row, s_slow);
            ImplicitMotion.SetAnimatesOffset(Row, true);
            Window = new Window
            {
                Content = new ScrollViewer
                {
                    Content = new StackPanel { Children = { Spacer, Wrap, Row, Wide } },
                    HorizontalScrollBarVisibility = sideways,
                },
                Width = 100,
                Height = 200,
                Background = Brushes.White,
            };
            Window.Show();
        }

        public Border Spacer { get; } = new() { Height = 20 };

        public WrapPanel Wrap { get; } = new();

        public Border Row { get; } = new() { Height = 20, Background = Brushes.Red };

        public Border Wide { get; } =
            new()
            {
                Height = 20,
                Width = 50,
                HorizontalAlignment = HorizontalAlignment.Left,
            };

        public Window Window { get; }

        public Task UntilMoving()
        {
            return HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return ImplicitMotion.IsActive(Row);
                },
                message: "The row did not start moving with its layout."
            );
        }

        public void Dispose() => Window.Close();
    }

    [AvaloniaTest]
    public async Task A_box_that_appears_is_drawn_where_it_is_arranged_and_then_moves()
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);
        scene.Spacer.Height = 60;
        scene.Panel.Children.Remove(scene.Moving);
        scene.Draw();

        // Put back below the spacer: it appears there rather than coming down from the window's top.
        scene.Panel.Children.Insert(1, scene.Moving);
        Assert.That(scene.Draw().Red, Is.EqualTo(60));

        await scene.UntilMoving(scene.Moving);
        scene.Spacer.Height = 100;
        Assert.That(scene.Draw().Red, Is.InRange(60, 79));
    }

    [AvaloniaTest]
    public async Task A_box_shown_again_or_given_another_item_goes_straight_to_its_place()
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);

        scene.Moving.IsVisible = false;
        scene.Spacer.Height = 60;
        scene.Draw();
        scene.Moving.IsVisible = true;
        Assert.That(scene.Draw().Red, Is.EqualTo(60), "A box shown again moved from where it was hidden.");

        // A recycled container: it gets the new item and its new place in the same frame.
        await scene.UntilMoving(scene.Moving);
        scene.Moving.DataContext = new object();
        scene.Spacer.Height = 100;
        Assert.That(scene.Draw().Red, Is.EqualTo(100), "A box given another item moved from the old item's place.");
    }

    [AvaloniaTest]
    public async Task A_suspended_box_follows_at_once_and_moves_again_when_resumed()
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);

        IDisposable outer = ImplicitMotion.Suspend(scene.Moving);
        IDisposable inner = ImplicitMotion.Suspend(scene.Moving);
        scene.Spacer.Height = 60;
        Assert.That(scene.Draw().Red, Is.EqualTo(60));

        inner.Dispose();
        inner.Dispose();
        scene.Spacer.Height = 80;
        Assert.That(scene.Draw().Red, Is.EqualTo(80), "The box moved while one suspension remained.");

        // The drop: the layout it settles on right after the drag ends moves from where the drag left it.
        outer.Dispose();
        scene.Spacer.Height = 120;
        Assert.That(scene.Draw().Red, Is.InRange(80, 99));
    }

    [AvaloniaTest]
    public async Task A_box_told_to_skip_its_next_move_jumps_once_and_then_moves_again()
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);

        // A drop: the reorder it makes is laid out in the next frame.
        ImplicitMotion.SkipNextMove(scene.Moving);
        scene.Spacer.Height = 60;
        Assert.That(scene.Draw().Red, Is.EqualTo(60));

        await scene.UntilMoving(scene.Moving);
        scene.Spacer.Height = 100;
        Assert.That(scene.Draw().Red, Is.InRange(60, 79));
    }

    // A parent that shrinks takes its new size at once while the box inside it moves up, and every templated control
    // clips: the box is cut off below the parent's new bottom unless the scroll viewer lets it through.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_box_moving_up_in_a_parent_that_shrank_is_drawn_only_where_the_scroll_viewer_unclips(
        bool unclips
    )
    {
        var spacer = new Border { Height = 60 };
        Border moving = Scene.Box(Brushes.Red, 0);
        ImplicitMotion.SetDuration(moving, s_slow);
        ImplicitMotion.SetAnimatesOffset(moving, true);
        var parent = new ContentControl { Content = new StackPanel { Children = { spacer, moving } } };
        var scrollViewer = new ScrollViewer { Content = new StackPanel { Children = { parent } } };
        ImplicitMotion.SetUnclipsMoves(scrollViewer, unclips);
        var window = new Window
        {
            Content = scrollViewer,
            Width = 100,
            Height = 200,
            Background = Brushes.White,
        };
        try
        {
            window.Show();
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return ImplicitMotion.IsActive(moving);
                },
                message: "The box did not start moving with its layout."
            );
            Assert.That(Scene.DrawRed(window), Is.EqualTo(60));

            // The parent is now 40 high; the box is still drawn near 60, below it.
            spacer.Height = 20;
            int red = Scene.DrawRed(window);
            if (unclips)
                Assert.That(red, Is.InRange(41, 60));
            else
                Assert.That(red, Is.EqualTo(-1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Turning_it_off_lets_the_box_jump_again()
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);

        ImplicitMotion.SetAnimatesOffset(scene.Moving, false);
        Assert.That(ImplicitMotion.IsActive(scene.Moving), Is.False);
        scene.Spacer.Height = 60;
        Assert.That(scene.Draw().Red, Is.EqualTo(60));
    }

    // A list row's drag handle can also be its expander. A click on it must leave the rows of the list moving; only a
    // drop that reorders them skips their move.
    [AvaloniaTest]
    public async Task A_click_on_a_drag_handle_leaves_the_rows_moving()
    {
        Border spacer = new() { Height = 20 };
        Border box = Scene.Box(Brushes.Red, 0);
        Interaction.GetBehaviors(box).Add(new GenericDragBehavior { DragControl = box });
        var list = new ItemsControl
        {
            ItemsSource = new[] { "spacer", "box" },
            ItemTemplate = new FuncDataTemplate<string>((item, _) => item == "spacer" ? spacer : box),
        };
        list.ContainerPrepared += (_, e) =>
        {
            ImplicitMotion.SetDuration(e.Container, s_slow);
            ImplicitMotion.SetAnimatesOffset(e.Container, true);
        };
        var window = new Window
        {
            Content = list,
            Width = 100,
            Height = 200,
            Background = Brushes.White,
        };
        try
        {
            window.Show();
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return list.ContainerFromIndex(1) is { } container && ImplicitMotion.IsActive(container);
                },
                message: "The row did not start moving with its layout."
            );
            Assert.That(Scene.DrawRed(window), Is.EqualTo(20));

            // An expander opens on the release, like the toggle a handle can be: the rows below move in the next frame.
            box.AddHandler(InputElement.PointerReleasedEvent, (_, _) => spacer.Height = 60, handledEventsToo: true);
            HeadlessTestHelpers.Click(box, ticks: 0);
            int red = Scene.DrawRed(window);
            Assert.That(list.ContainerFromIndex(1)!.Bounds.Y, Is.EqualTo(60), "The release did not move the row.");
            Assert.That(red, Is.InRange(20, 39));
        }
        finally
        {
            window.Close();
        }
    }

    // A box given another item while suspended has no old place to move from when the suspension ends.
    [AvaloniaTest]
    public async Task A_box_given_another_item_while_suspended_goes_straight_to_its_place_when_resumed()
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);

        IDisposable suspension = ImplicitMotion.Suspend(scene.Moving);
        scene.Moving.DataContext = new object();
        suspension.Dispose();
        scene.Spacer.Height = 60;
        Assert.That(scene.Draw().Red, Is.EqualTo(60));
    }

    // Suspending or turning off a box that is still on its way lets the next layout put it in place at once.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_box_stopped_mid_move_follows_the_next_layout_at_once(bool suspend)
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);
        scene.Spacer.Height = 60;
        Assert.That(scene.Draw().Red, Is.InRange(20, 39), "The box was not on its way.");

        using IDisposable suspension = suspend ? ImplicitMotion.Suspend(scene.Moving) : Disposable.Empty;
        if (!suspend)
            ImplicitMotion.SetAnimatesOffset(scene.Moving, false);
        scene.Spacer.Height = 100;
        Assert.That(scene.Draw().Red, Is.EqualTo(100));
    }
}
