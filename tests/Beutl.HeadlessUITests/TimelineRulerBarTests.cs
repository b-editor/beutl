using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class TimelineRulerBarTests
{
    public enum RulerDragEnd { CaptureLoss, CaptureMoved, Playback, Escape, Undo }

    [AvaloniaTest]
    [TestCase("marker", RulerDragEnd.CaptureLoss)]
    [TestCase("marker", RulerDragEnd.Playback)]
    [TestCase("marker", RulerDragEnd.Escape)]
    [TestCase("marker", RulerDragEnd.Undo)]
    [TestCase("end", RulerDragEnd.CaptureLoss)]
    [TestCase("end", RulerDragEnd.Playback)]
    [TestCase("end", RulerDragEnd.Escape)]
    [TestCase("end", RulerDragEnd.Undo)]
    [TestCase("marker", RulerDragEnd.CaptureMoved)]
    [TestCase("end", RulerDragEnd.CaptureMoved)]
    [TestCase("start", RulerDragEnd.CaptureLoss)]
    [TestCase("start", RulerDragEnd.Escape)]
    public async Task Capture_loss_and_playback_keep_a_ruler_drag_and_Escape_and_Undo_revert_it(string target, RulerDragEnd end)
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("timeline-ruler-drag-end", MediaTime.FromSeconds(2));
        var editor = (EditViewModel)host.Model.EditorContext;
        HistoryManager history = editor.HistoryManager;
        Scene scene = host.Scene;
        Window window = host.Window;
        var marker = new SceneMarker(MediaTime.FromSeconds(0.8), name: "Cue");
        scene.Markers.Add(marker);
        history.Commit();
        history.ExecuteInTransaction(() => marker.Note.Value = "earlier", "Earlier");
        HeadlessTestHelpers.Render();
        int undoCount = history.UndoCount;
        IPointer? pointer = null;
        host.RulerBar.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
            RoutingStrategies.Bubble, handledEventsToo: true);

        // 150 px per second: the marker sits at 120 px, the ending bar at 300 px and the starting bar at 0 px.
        (double from, double to, MediaTime initial, MediaTime reached) = target switch
        {
            "marker" => (120d, 180d, MediaTime.FromSeconds(0.8), MediaTime.FromSeconds(1.2)),
            "end" => (298d, 270d, MediaTime.FromSeconds(2), MediaTime.FromSeconds(1.8)),
            _ => (2d, 30d, MediaTime.Zero, MediaTime.FromSeconds(0.2))
        };
        // Markers are in the lower part of the ruler, and the bars of the range in the upper one.
        double y = target == "marker" ? 26 : 8;
        Point press = host.Ruler.TranslatePoint(new Point(from, y), window)!.Value;
        Point moved = host.Ruler.TranslatePoint(new Point(to, y), window)!.Value;
        window.MouseMove(press);
        window.MouseDown(press, MouseButton.Left);
        window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render();
        Assert.That(Value(), Is.EqualTo(reached));
        Assert.That(history.IsEditing, Is.True, "The drag must hold an edit session.");
        // The scale under the press holds the capture, inside the ruler bar that the drag watches.
        Assert.That(pointer!.Captured, Is.SameAs(host.Ruler));

        switch (end)
        {
            case RulerDragEnd.CaptureLoss:
                pointer!.Capture(null);
                break;
            case RulerDragEnd.CaptureMoved:
                pointer!.Capture(host.Timeline);
                break;
            case RulerDragEnd.Playback:
                editor.Player.IsPlaying.Value = true;
                HeadlessTestHelpers.Settle();
                editor.Player.IsPlaying.Value = false;
                break;
            case RulerDragEnd.Escape:
                window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                window.KeyRelease(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                break;
            case RulerDragEnd.Undo:
                Assert.That(await editor.UndoAsync(), Is.True);
                break;
        }

        HeadlessTestHelpers.Settle();
        Assert.That(history.IsEditing, Is.False, "The end closes the session before any release.");
        // The pointer no longer holds the marker or bar, so a further move or release changes nothing.
        window.MouseMove(moved + new Vector(30, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(moved + new Vector(30, 0), MouseButton.Left);
        HeadlessTestHelpers.Settle();

        bool kept = end is RulerDragEnd.CaptureLoss or RulerDragEnd.CaptureMoved or RulerDragEnd.Playback;
        Assert.Multiple(() =>
        {
            Assert.That(Value(), Is.EqualTo(kept ? reached : initial));
            Assert.That(scene.Start.Value + scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(target == "end" && kept ? 1.8 : 2)));
            Assert.That(marker.Note.Value, Is.EqualTo("earlier"), "Undo during the drag leaves earlier history alone.");
            Assert.That(history.UndoCount, Is.EqualTo(undoCount + (kept ? 1 : 0)));
            Assert.That(history.IsEditing, Is.False);
            Assert.That(host.View._mouseFlag, Is.EqualTo(TimelineHelper.MouseFlags.Free));
        });

        if (kept)
        {
            Assert.That(history.Undo(), Is.True);
            Assert.That(Value(), Is.EqualTo(initial), "The drag is one entry.");
        }

        MediaTime Value() => target switch
        {
            "marker" => marker.Time.Value,
            "end" => scene.Duration.Value,
            _ => scene.Start.Value
        };
    }

    [AvaloniaTest]
    [TestCase(640, false)]
    [TestCase(960, false)]
    [TestCase(640, true)]
    [TestCase(960, true)]
    public async Task Compact_ruler_aligns_with_content_and_preserves_pointer_operations(int width, bool light)
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "timeline-ruler",
            MediaTime.FromSeconds(2),
            [new ElementDescription(MediaTime.FromSeconds(0.2), MediaTime.FromSeconds(1.2), 0,
                new ElementSource.EngineObject(() => new RectShape()))],
            width: width,
            theme: light ? ThemeVariant.Light : ThemeVariant.Dark);
        TimelineTabViewModel model = host.Model;
        Scene scene = host.Scene;
        TimelineTabView view = host.View;
        Window window = host.Window;
        Border bar = host.RulerBar;
        TimelineScale ruler = host.Ruler;
        ScrollViewer content = host.Content;
        Panel timeline = host.Timeline;
        var marker = new SceneMarker(MediaTime.FromSeconds(0.8), name: "Cue");
        scene.Markers.Add(marker);
        HeadlessTestHelpers.Render();
        CheckLayout();

        // The ruler seeks along its time axis at any height.
        Click(ruler, new Point(75, 24));
        Assert.That(model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        Click(bar, new Point(90, 4));
        Assert.That(model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.6)));

        Drag(ruler, new Point(120, 26), new Point(180, 26), TimelineHelper.MouseFlags.MarkerPressed);
        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(1.2)));

        // Playback range handles are hit in the ruler's own coordinates.
        Drag(ruler, new Point(298, 8), new Point(270, 8), TimelineHelper.MouseFlags.EndingBarMarkerPressed);
        Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1.8)));
        Drag(ruler, new Point(2, 8), new Point(30, 8), TimelineHelper.MouseFlags.StartingBarMarkerPressed);
        Assert.That(scene.Start.Value, Is.EqualTo(MediaTime.FromSeconds(0.2)));
        Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1.6)));

        model.Options.Value = model.Options.Value with { Offset = new System.Numerics.Vector2(75, 0) };
        HeadlessTestHelpers.Render();
        Assert.That(content.Offset.X, Is.EqualTo(75));
        CheckLayout();
        Click(bar, new Point(75, 4));
        Assert.That(model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));

        Point zoomPoint = bar.TranslatePoint(new Point(100, 4), window)!.Value;
        window.MouseWheel(zoomPoint, new Vector(0, 1), TimelineTestHost.CommandModifier);
        HeadlessTestHelpers.Render();
        Assert.That(model.Options.Value.Scale, Is.EqualTo(1.2f).Within(0.0001));
        CheckLayout();

        void CheckLayout()
        {
            Assert.Multiple(() =>
            {
                Assert.That(bar.Bounds.Height, Is.EqualTo(38));
                Assert.That(ruler.Bounds.Height, Is.EqualTo(bar.Bounds.Height));
                Assert.That(ruler.TranslatePoint(default, bar)!.Value, Is.EqualTo(default(Point)));
                Assert.That(ruler.TranslatePoint(new Point(0, ruler.Bounds.Height), view)!.Value.Y,
                    Is.EqualTo(content.TranslatePoint(default, view)!.Value.Y));
                Assert.That(ruler.TranslatePoint(new Point(100, 0), view)!.Value.X,
                    Is.EqualTo(timeline.TranslatePoint(new Point(100 + content.Offset.X, 0), view)!.Value.X).Within(0.001));
            });
        }

        void Click(Control control, Point position)
        {
            Point point = control.TranslatePoint(position, window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            HeadlessTestHelpers.Render();
        }

        void Drag(Control control, Point from, Point to, TimelineHelper.MouseFlags expectedMode)
        {
            Point start = control.TranslatePoint(from, window)!.Value;
            Point end = control.TranslatePoint(to, window)!.Value;
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            Assert.That(view._mouseFlag, Is.EqualTo(expectedMode));
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            HeadlessTestHelpers.Render();
            Assert.That(view._mouseFlag, Is.EqualTo(TimelineHelper.MouseFlags.Free));
        }
    }

    // The name of a marker is as good a hold as its line, which stays as far from the pointer as it was.
    [AvaloniaTest]
    public async Task A_marker_is_dragged_by_its_name()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("timeline-marker-name", MediaTime.FromSeconds(10));
        var marker = new SceneMarker(MediaTime.FromSeconds(1), name: "A long name");
        host.Scene.Markers.Add(marker);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Ruler.MarkerTags.Single().Width, Is.GreaterThan(60));

        // The line is at 150 px.
        Point from = host.Ruler.TranslatePoint(new Point(200, 26), host.Window)!.Value;
        host.Window.MouseMove(from);
        host.Window.MouseDown(from, MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "A press moves nothing.");
        host.Window.MouseMove(from + new Vector(150, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(from + new Vector(150, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();

        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [AvaloniaTest]
    public async Task The_name_of_a_marker_ends_before_the_next_one_until_the_pointer_is_on_it()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("timeline-marker-room", MediaTime.FromSeconds(10));
        SceneMarker[] markers =
        [
            new(MediaTime.FromSeconds(1), name: "A long name"),
            new(MediaTime.FromSeconds(1.4), name: "Another one"),
            new(MediaTime.FromSeconds(1.6), name: "A"),
            new(MediaTime.FromSeconds(1.8), name: ""),
        ];
        foreach (SceneMarker marker in markers) host.Scene.Markers.Add(marker);
        HeadlessTestHelpers.Render(2);

        // The markers are at 150, 210, 240 and 270 px.
        Assert.Multiple(() =>
        {
            Assert.That(TagOf(0), Is.EqualTo((150d, true)));
            Assert.That(host.Ruler.MarkerTags[0].Width, Is.EqualTo(58), "It leaves a gap before the next.");
            Assert.That(TagOf(1), Is.EqualTo((210d, false)), "There is no room for more than an ellipsis.");
            Assert.That(TagOf(2), Is.EqualTo((240d, true)), "A name that fits shows, however short it is.");
            Assert.That(TagOf(3), Is.EqualTo((270d, false)));
        });

        host.Window.MouseMove(host.Ruler.TranslatePoint(new Point(180, 26), host.Window)!.Value);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Ruler.MarkerTags[0].Width, Is.GreaterThan(70), "The whole name lies over the next.");
        Assert.That(host.Ruler.HitTestMarker(222, 26), Is.SameAs(markers[0]));

        host.Window.MouseMove(host.Ruler.TranslatePoint(new Point(500, 26), host.Window)!.Value);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Ruler.MarkerTags[0].Width, Is.EqualTo(58));

        (double, bool) TagOf(int index) => (host.Ruler.MarkerTags[index].X, host.Ruler.MarkerTags[index].ShowsName);
    }

    // Without markers there is nothing below the times, so they stand in the middle of the ruler.
    [AvaloniaTest]
    public async Task The_times_make_room_for_the_markers_only_while_there_are_any()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("timeline-ruler-lines", MediaTime.FromSeconds(10));
        TimelineScale ruler = host.Ruler;
        SceneMarker first = new(MediaTime.FromSeconds(1), name: "First"), second = new(MediaTime.FromSeconds(2), name: "Second");
        Assert.That(ruler.TimesMiddle, Is.EqualTo(19));

        host.Scene.Markers.Add(first);
        HeadlessTestHelpers.Render();
        Assert.That(ruler.TimesMiddle, Is.GreaterThan(9), "They move there.");
        await WaitForTimesAsync(ruler, 9);

        host.Scene.Markers.Add(second);
        host.Scene.Markers.Remove(first);
        HeadlessTestHelpers.Render();
        Assert.That(ruler.TimesMiddle, Is.EqualTo(9), "One marker is left.");

        host.Scene.Markers.Remove(second);
        await WaitForTimesAsync(ruler, 19);
    }

    private static Task WaitForTimesAsync(TimelineScale ruler, double middle) => HeadlessTestHelpers.WaitUntilAsync(() =>
    {
        HeadlessTestHelpers.Render();
        return ruler.TimesMiddle == middle;
    });

    [AvaloniaTest]
    public async Task A_timeline_that_opens_with_markers_has_the_times_above_them_at_once()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "timeline-ruler-open", MediaTime.FromSeconds(10), show: false);
        host.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), name: "Cue"));

        host.Window.Show();
        HeadlessTestHelpers.Render();

        Assert.That(host.Ruler.TimesMiddle, Is.EqualTo(9));
    }

    [AvaloniaTest]
    public void The_handle_of_the_start_is_half_of_the_one_at_the_present_time()
    {
        Assert.Multiple(() =>
        {
            for (double y = 0.25; y < 16; y += 0.5)
            {
                for (double x = 0.25; x < 8; x += 0.5)
                {
                    bool inside = TimelineScale.Playhead.FillContains(new Point(x, y));
                    Assert.That(TimelineScale.Playhead.FillContains(new Point(-x, y)), Is.EqualTo(inside), $"-{x}, {y}");
                    Assert.That(TimelineScale.StartHandle.FillContains(new Point(x, y)), Is.EqualTo(inside), $"{x}, {y}");
                    Assert.That(TimelineScale.StartHandle.FillContains(new Point(-x, y)), Is.False, $"start at -{x}, {y}");
                }
            }
        });
    }

    // The head of the seek bar is over the handles, so its line must not end where it stands on one of them.
    [AvaloniaTest]
    public async Task The_seek_bar_is_over_the_start_and_the_end()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "timeline-ruler-overlap", MediaTime.FromSeconds(2), theme: ThemeVariant.Dark);
        host.Scene.Start.Value = MediaTime.FromSeconds(0.5);
        IEditorClock clock = ((EditViewModel)host.Model.EditorContext).GetRequiredService<IEditorClock>();

        foreach (double seconds in new[] { 0.5, 2.5 })
        {
            clock.Seek(MediaTime.FromSeconds(seconds));
            HeadlessTestHelpers.Render(2);
            using WriteableBitmap frame = host.Window.CaptureRenderedFrame()!;
            Assert.Multiple(() =>
            {
                foreach ((Control control, double y) in new (Control, double)[] { (host.Ruler, 28), (host.Content, 60) })
                {
                    Point point = control.TranslatePoint(new Point(seconds * 150, y), host.Window)!.Value;
                    (int r, _, int b) = HeadlessTestHelpers.ReadPixel(frame, new PixelPoint((int)point.X, (int)point.Y));
                    Assert.That(b, Is.GreaterThan(r), $"{control.Name} at {seconds} s");
                }
            });
        }
    }

    // The ruler draws the seek bar, so it is drawn again on every frame of playback, while its texts stay. Two markers of
    // one name share a text.
    [AvaloniaTest]
    public async Task Moving_the_seek_bar_lays_out_none_of_the_ruler_s_texts_and_a_new_theme_lays_them_out_again()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "timeline-ruler-texts", MediaTime.FromSeconds(10), theme: ThemeVariant.Dark);
        host.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(0.8), name: "Cue"));
        host.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1.6), name: "Cue"));
        IEditorClock clock = ((EditViewModel)host.Model.EditorContext).GetRequiredService<IEditorClock>();
        TimelineScale ruler = host.Ruler;
        await WaitForTimesAsync(ruler, 9);
        int made = ruler.LabelLayoutsMade;
        byte[] before = HeadlessTestHelpers.CaptureFramePixels(host.Window).Pixels;

        for (int frame = 1; frame <= 10; frame++)
        {
            clock.Seek(MediaTime.FromFrames(frame, new Rational(30)));
            HeadlessTestHelpers.Render();
        }

        clock.Seek(MediaTime.Zero);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(made, Is.GreaterThan(1), "The ticks and the marker have texts.");
            Assert.That(ruler.LabelLayoutsMade, Is.EqualTo(made), "The seek bar moved, and the texts stayed.");
            Assert.That(HeadlessTestHelpers.CaptureFramePixels(host.Window).Pixels, Is.EqualTo(before),
                "The kept texts are drawn as they were.");
        });

        host.Window.RequestedThemeVariant = ThemeVariant.Light;
        HeadlessTestHelpers.Render();
        Assert.That(ruler.LabelLayoutsMade, Is.GreaterThan(made), "A new theme's brushes lay the texts out again.");
    }
}
