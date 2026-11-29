using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Beutl.Controls;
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
            Window = new Window { Content = Panel, Width = 100, Height = 200, Background = Brushes.White };
            Window.Show();
        }

        public Border Spacer { get; } = new() { Height = 20 };

        public Border Moving { get; }

        public StackPanel Panel { get; }

        public Window Window { get; }

        // Where the red box and the blue box are drawn in a new frame: the top row of each, or -1.
        public (int Red, int Blue) Draw()
        {
            HeadlessTestHelpers.Render();
            using WriteableBitmap frame = Window.CaptureRenderedFrame()
                ?? throw new InvalidOperationException("The window has not rendered a frame.");
            return (Top(frame, 10, IsRed), Top(frame, 50, IsBlue));
        }

        public Task UntilMoving(Visual visual)
        {
            return HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return ImplicitMotion.IsActive(visual);
            }, message: "The box did not start moving with its layout.");
        }

        public void Dispose() => Window.Close();

        private static Border Box(IBrush brush, double left) => new()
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
    public async Task Turning_it_off_lets_the_box_jump_again()
    {
        using var scene = new Scene();
        await scene.UntilMoving(scene.Moving);

        ImplicitMotion.SetAnimatesOffset(scene.Moving, false);
        Assert.That(ImplicitMotion.IsActive(scene.Moving), Is.False);
        scene.Spacer.Height = 60;
        Assert.That(scene.Draw().Red, Is.EqualTo(60));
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
        if (!suspend) ImplicitMotion.SetAnimatesOffset(scene.Moving, false);
        scene.Spacer.Height = 100;
        Assert.That(scene.Draw().Red, Is.EqualTo(100));
    }
}
