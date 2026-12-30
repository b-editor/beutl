using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// The picture of the whole timeline that its scroll bar grows into.
[TestFixture]
public class TimelineOverviewTests
{
    [AvaloniaTest]
    public async Task It_is_there_while_the_pointer_is_on_the_line_and_not_while_something_is_dragged_over_it()
    {
        using TimelineTestHost host = await OpenAsync("overview-open");
        TimelineOverview overview = Find(host);
        HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineOverviewTests), "closed");
        Assert.That(overview.HitTest(new Point(300, 5)), Is.False, "The elements there can be reached.");

        host.Window.MouseDown(new Point(700, 250), MouseButton.Left);
        host.Window.MouseMove(At(host, 0.5), RawInputModifiers.LeftMouseButton);
        Assert.That(overview.IsAboutToOpen, Is.False);
        host.Window.MouseUp(At(host, 0.5), MouseButton.Left);

        host.Window.MouseMove(At(host, 0.5));
        Assert.That(overview.IsAboutToOpen, Is.True);
        host.Window.MouseWheel(At(host, 0.5), new Vector(0, -1));
        Assert.That(overview.IsAboutToOpen, Is.False, "It would be in the way of a scroll.");

        await HoverAsync(host);
        Assert.That(overview.HitTest(new Point(300, 5)), Is.True);
        host.Window.MouseMove(new Point(700, 250));
        await HeadlessTestHelpers.WaitUntilAsync(() => !overview.IsOpen && overview.Openness == 0, TestLimits.Hang);

        host.Scene.Children.Clear();
        host.Window.MouseMove(At(host, 0.5));
        Assert.That(overview.IsAboutToOpen, Is.False, "There is nothing to see of an empty scene.");
    }

    [AvaloniaTest]
    public async Task Its_frame_scrolls_as_far_as_the_end_and_leaves_the_playhead_alone()
    {
        using TimelineTestHost host = await OpenAsync("overview-scroll");
        TimelineOverview overview = Find(host);
        host.Model.Seek(MediaTime.FromSeconds(3));
        (double left, double width) = overview.GetFrame();
        Assert.That(left, Is.Zero);
        Assert.That(width / overview.Bounds.Width, Is.EqualTo(ViewSeconds(host) / 60).Within(0.001));

        // The line is taken before it has grown.
        await HeadlessTestHelpers.WaitUntilAsync(() => Settle(overview.Bounds.Width > 0), TestLimits.Hang);
        Point press = At(host, 0.05);
        host.Window.MouseDown(press, MouseButton.Left);
        host.Window.MouseMove(press + new Point(100, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(overview.GetFrame().Left, Is.EqualTo(100).Within(0.5));
        Assert.That(StartSeconds(host), Is.EqualTo(100 / overview.Bounds.Width * 60).Within(0.05));

        host.Window.MouseMove(press + new Point(3000, -80), RawInputModifiers.LeftMouseButton);
        Assert.That(StartSeconds(host) + ViewSeconds(host), Is.EqualTo(60).Within(0.05));
        Assert.That(overview.IsOpen, Is.True, "A drag goes on where the pointer has left it.");
        host.Window.MouseUp(press + new Point(3000, -80), MouseButton.Left);
        await HeadlessTestHelpers.WaitUntilAsync(() => !overview.IsOpen, TestLimits.Hang);
        Assert.That(host.Model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
    }

    [AvaloniaTest]
    public async Task An_edge_of_the_frame_zooms_and_the_other_one_stays()
    {
        using TimelineTestHost host = await OpenAsync("overview-zoom");
        TimelineOverview overview = Find(host);
        await HoverAsync(host);
        // The middle of the timeline comes to the middle of the view.
        HeadlessTestHelpers.Click(host.Window, At(host, 0.5));
        Assert.That(StartSeconds(host) + (ViewSeconds(host) / 2), Is.EqualTo(30).Within(0.05));

        double start = StartSeconds(host), end = start + ViewSeconds(host), second = overview.Bounds.Width / 60;
        (double left, double width) = overview.GetFrame();
        Drag(host, (left + width) / overview.Bounds.Width, 10 * second);
        Assert.That((StartSeconds(host), StartSeconds(host) + ViewSeconds(host)), Is.EqualTo((start, end + 10)).Using(Near));

        Drag(host, overview.GetFrame().Left / overview.Bounds.Width, 5 * second);
        Assert.That((StartSeconds(host), StartSeconds(host) + ViewSeconds(host)), Is.EqualTo((start + 5, end + 10)).Using(Near));

        // The room behind the end stays in view, and goes little by little when it is the end that moves.
        host.Model.Options.Value = host.Model.Options.Value with { Offset = new((float)MediaTime.FromSeconds(52).TimeToPixel(host.Model.Options.Value.Scale), 0) };
        (start, end) = (52, 52 + ViewSeconds(host));
        Assert.That(end, Is.GreaterThan(61));
        Drag(host, overview.GetFrame().Left / overview.Bounds.Width, second);
        Assert.That((StartSeconds(host), StartSeconds(host) + ViewSeconds(host)), Is.EqualTo((start + 1, end)).Using(Near));

        Point press = At(host, 1) - new Point(2, 0);
        host.Window.MouseDown(press, MouseButton.Left);
        host.Window.MouseMove(press - new Point(1, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(StartSeconds(host) + ViewSeconds(host), Is.EqualTo(end).Within(0.3));
        host.Window.MouseMove(press - new Point(45, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(press - new Point(45, 0), MouseButton.Left);
        Assert.That((StartSeconds(host), StartSeconds(host) + ViewSeconds(host)), Is.EqualTo((start + 1, 60 - (45 / second))).Using(Near));
    }

    [AvaloniaTest]
    public async Task A_double_click_shows_the_whole_timeline_and_the_next_one_goes_back()
    {
        using TimelineTestHost host = await OpenAsync("overview-whole");
        TimelineOverview overview = Find(host);
        host.Model.Options.Value = host.Model.Options.Value with { Offset = new(1500, 0) };
        await HoverAsync(host);
        (double left, double width) before = overview.GetFrame();

        // Beside the frame, where the first of the two presses scrolls.
        DoubleClick(host, 0.95);
        await HeadlessTestHelpers.WaitUntilAsync(() => Settle(overview.GetFrame() == (0, overview.Bounds.Width)), TestLimits.Hang);
        Assert.That(ViewSeconds(host), Is.GreaterThan(60));

        DoubleClick(host, 0.5);
        await HeadlessTestHelpers.WaitUntilAsync(() => Settle(Math.Abs(overview.GetFrame().Left - before.left) < 0.5
            && Math.Abs(overview.GetFrame().Width - before.width) < 0.5), TestLimits.Hang);
    }

    [AvaloniaTest]
    public async Task What_an_agent_changed_stays_marked_on_the_way_there()
    {
        using TimelineTestHost host = await OpenAsync("overview-agent");
        var marks = host.Model.EditorContext.GetRequiredService<AgentEditMarks>();
        var agent = HistoryOrigin.ForExternalMcp("agent");
        marks.Show(agent, [new AgentElementEdit(host.Scene.Children[^1], AgentElementChange.Changed, ["Opacity"])], 1);
        marks.FinishOutsideTurns();
        await HoverAsync(host);
        HeadlessTestHelpers.Click(host.Window, At(host, 0.95));
        Assert.That(marks.Marks.Value, Has.Length.EqualTo(1));
    }

    private static readonly Comparison<(double, double)> Near = (a, b)
        => Math.Abs(a.Item1 - b.Item1) < 0.05 && Math.Abs(a.Item2 - b.Item2) < 0.05 ? 0 : 1;

    // A minute with an element every five seconds.
    private static Task<TimelineTestHost> OpenAsync(string name)
        => TimelineTestHost.CreateAsync(name, MediaTime.FromSeconds(60),
            [.. Enumerable.Range(0, 12).Select(i => new ElementDescription(
                MediaTime.FromSeconds(i * 5), MediaTime.FromSeconds(4), i % 3, new ElementSource.EngineObject(() => new RectShape())))],
            theme: ThemeVariant.Dark);

    private static TimelineOverview Find(TimelineTestHost host) => host.View.FindControl<TimelineOverview>("Overview")!;

    // A place on the line, which is also on the open overview.
    private static Point At(TimelineTestHost host, double share)
    {
        TimelineOverview overview = Find(host);
        return overview.TranslatePoint(new Point(overview.Bounds.Width * share, overview.Bounds.Height - 5), host.Window)!.Value;
    }

    private static double StartSeconds(TimelineTestHost host)
        => ((double)host.Model.Options.Value.Offset.X).PixelToTime(host.Model.Options.Value.Scale).ToSeconds();

    private static double ViewSeconds(TimelineTestHost host)
        => host.Content.Viewport.Width.PixelToTime(host.Model.Options.Value.Scale).ToSeconds();

    private static bool Settle(bool isDone)
    {
        HeadlessTestHelpers.Render();
        return isDone;
    }

    private static async Task HoverAsync(TimelineTestHost host)
    {
        host.Window.MouseMove(At(host, 0.5));
        await HeadlessTestHelpers.WaitUntilAsync(() => Settle(Find(host) is { IsOpen: true, Openness: 1 }), TestLimits.Hang);
    }

    private static void Drag(TimelineTestHost host, double share, double distance)
    {
        Point press = At(host, share);
        host.Window.MouseDown(press, MouseButton.Left);
        host.Window.MouseMove(press + new Point(distance, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(press + new Point(distance, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();
    }

    private static void DoubleClick(TimelineTestHost host, double share)
    {
        for (int i = 0; i < 2; i++)
        {
            host.Window.MouseDown(At(host, share), MouseButton.Left);
            host.Window.MouseUp(At(host, share), MouseButton.Left);
        }
    }
}
