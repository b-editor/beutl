using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Vector2 = System.Numerics.Vector2;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class TimelineScrollTests
{
    [AvaloniaTest]
    public async Task Adding_an_element_at_the_end_scrolls_it_to_the_left_margin_on_a_wide_view()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("timeline-scroll-wide", MediaTime.FromSeconds(5),
            width: 740);
        Assert.That(host.Timeline.Bounds.Width, Is.EqualTo(MediaTime.FromSeconds(5).TimeToPixel(1) + 500));

        host.Window.Width = 1881;
        HeadlessTestHelpers.Render();
        MediaTime start = MediaTime.FromSeconds(20);
        var clip = new ElementDescription(start, MediaTime.FromSeconds(0.5), 0,
            new ElementSource.EngineObject(() => new RectShape()));
        Assert.That((await host.Model.AddElementWithResultAsync(clip)).IsSuccess, Is.True);

        double expectedOffset = start.TimeToPixel(1) - 40;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Math.Abs(host.Content.Offset.X - expectedOffset) < 0.5;
        }, TimeSpan.FromSeconds(3), "The added element did not reach the 40 px left margin.");
        Assert.That(host.Model.Options.Value.Offset.X, Is.EqualTo(expectedOffset).Within(0.5));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Touchpad_preserves_gesture_axes_and_direction(bool swap, bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(_ => true, swap);
        foreach (RawInputModifiers modifiers in new[] { RawInputModifiers.None, RawInputModifiers.Shift })
        {
            foreach (Vector delta in new[] { new Vector(0, -1), new Vector(-1, 0), new Vector(-0.4, -0.7), new Vector(0.25, 0.5) })
            {
                session.ResetOffset();
                session.Scroll(delta, ruler, modifiers);
                Assert.Multiple(() =>
                {
                    Assert.That(session.Content.Offset.X, Is.EqualTo(300 - delta.X * 50).Within(0.001));
                    Assert.That(session.Content.Offset.Y, Is.EqualTo(200 - delta.Y * 50).Within(0.001));
                    Assert.That(session.Pane.Offset.Y, Is.EqualTo(session.Content.Offset.Y).Within(0.001));
                    Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(1));
                });
            }
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Mouse_keeps_scroll_setting_and_shift_behavior(bool swap)
    {
        // The public constructor also exercises the native detector's headless fallback.
        using TimelineSession session = await TimelineSession.CreateAsync(null, swap);
        foreach (RawInputModifiers modifiers in new[] { RawInputModifiers.None, RawInputModifiers.Shift })
        {
            session.ResetOffset();
            session.Scroll(new Vector(0, -0.25), false, modifiers);
            bool vertical = swap ^ (OperatingSystem.IsWindows() && modifiers == RawInputModifiers.Shift);
            Assert.Multiple(() =>
            {
                Assert.That(session.Content.Offset.X, Is.EqualTo(vertical ? 300 : 312.5).Within(0.001));
                Assert.That(session.Content.Offset.Y, Is.EqualTo(vertical ? 212.5 : 200).Within(0.001));
            });
        }
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Precise_mouse_wheel_respects_axis_setting_in_content_and_ruler(bool swap, bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, swap);
        session.ScrollWithPlatformInfo(new Vector(0, -0.2), ruler,
            new PointerWheelPlatformDeltaInfo(KnownPointerWheelPlatformDeltaFormats.MacOS, new Vector(0, -2), PointerWheelPlatformDeltaUnit.Pixels));
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(swap ? 300 : 310).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(swap ? 210 : 200).Within(0.001));
            Assert.That(session.Pane.Offset.Y, Is.EqualTo(session.Content.Offset.Y).Within(0.001));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Wheel_gesture_events_and_inertia_drive_timeline_axes_with_production_detector(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, swap: false);
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        (IInputElement source, Point point) = session.HitTarget(ruler);

        source.RaiseEvent(new PointerTouchPadWheelGestureStartedEventArgs(
            source, pointer, session.Window, point, 1, PointerPointProperties.None, KeyModifiers.None, isInertial: false));
        source.RaiseEvent(new PointerWheelEventArgs(
            source, pointer, session.Window, point, 2, PointerPointProperties.None, KeyModifiers.None, new Vector(-0.4, -0.7)));
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(320).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(235).Within(0.001));
        });

        source.RaiseEvent(new PointerTouchPadWheelGestureEndedEventArgs(
            source, pointer, session.Window, point, 3, PointerPointProperties.None, KeyModifiers.None));

        session.ResetOffset();
        source.RaiseEvent(new PointerTouchPadWheelGestureStartedEventArgs(
            source, pointer, session.Window, point, 4, PointerPointProperties.None, KeyModifiers.None, isInertial: true));
        source.RaiseEvent(new PointerWheelEventArgs(
            source, pointer, session.Window, point, 5, PointerPointProperties.None, KeyModifiers.None, new Vector(-0.4, -0.7))
        {
            IsInertial = true
        });
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(320).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(235).Within(0.001));
        });
        source.RaiseEvent(new PointerTouchPadWheelGestureEndedEventArgs(
            source, pointer, session.Window, point, 6, PointerPointProperties.None, KeyModifiers.None)
        {
            IsInertial = true
        });

        // After the gesture ends, a regular wheel event follows the timeline's horizontal-scroll default.
        session.ResetOffset();
        source.RaiseEvent(new PointerWheelEventArgs(
            source, pointer, session.Window, point, 7, PointerPointProperties.None, KeyModifiers.None, new Vector(0, -0.5)));
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(325).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(200).Within(0.001));
        });
    }

    [AvaloniaTest]
    [TestCase(KnownPointerWheelPlatformDeltaFormats.X11, PointerWheelPlatformDeltaUnit.DeviceUnits, true)]
    [TestCase(KnownPointerWheelPlatformDeltaFormats.X11, PointerWheelPlatformDeltaUnit.Detents, false)]
    [TestCase(KnownPointerWheelPlatformDeltaFormats.Wayland, PointerWheelPlatformDeltaUnit.Pixels, true)]
    [TestCase(KnownPointerWheelPlatformDeltaFormats.Wayland, PointerWheelPlatformDeltaUnit.Value120, false)]
    public async Task Linux_continuous_scroll_preserves_axes_while_discrete_wheel_follows_setting(
        string format, PointerWheelPlatformDeltaUnit unit, bool expectedGesture)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, swap: false);
        session.ScrollWithPlatformInfo(new Vector(-0.4, -0.7), ruler: false,
            new PointerWheelPlatformDeltaInfo(format, new Vector(-4, -7), unit));
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(expectedGesture ? 320 : 335).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(expectedGesture ? 235 : 220).Within(0.001));
        });
    }

    [AvaloniaTest]
    public async Task Input_source_is_checked_for_each_scroll()
    {
        bool touchpad = true;
        using TimelineSession session = await TimelineSession.CreateAsync(_ => touchpad, false);
        session.Scroll(new Vector(0, -1), false);
        Assert.That(session.Content.Offset, Is.EqualTo(new Vector(300, 250)));
        touchpad = false;
        session.Scroll(new Vector(0, -1), false);
        Assert.That(session.Content.Offset, Is.EqualTo(new Vector(350, 250)));
        touchpad = true;
        session.Scroll(new Vector(-1, 0), true);
        Assert.That(session.Content.Offset, Is.EqualTo(new Vector(400, 250)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Command_scroll_keeps_zoom_anchored_to_pointer(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(
            _ => throw new AssertionException("Zoom must not depend on the scroll device."), false);
        session.Scroll(new Vector(0, 1), ruler, TimelineTestHost.CommandModifier);
        Assert.Multiple(() =>
        {
            Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(1.2f).Within(0.0001));
            Assert.That((session.Content.Offset.X + 100) / session.Model.Options.Value.Scale,
                Is.EqualTo(400).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(200));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Touchpad_pinch_keeps_zoom_anchored_to_pointer(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, false);
        double scale = 1;
        foreach (double delta in new[] { 0.2, -0.1, 0.001 })
        {
            PointerDeltaEventArgs args = session.Pinch(delta, ruler);
            scale *= 1 + delta;
            Assert.Multiple(() =>
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(scale).Within(0.0001));
                Assert.That((session.Content.Offset.X + 100) / session.Model.Options.Value.Scale,
                    Is.EqualTo(400).Within(0.001));
                Assert.That(session.Content.Offset.Y, Is.EqualTo(200));
            });
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Windows_touchpad_zoom_zooms_like_a_pinch(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, false);
        double scale = 1;
        // Both steps start from a whole offset: from a fractional one the view zooms around the panel's
        // pixel-rounded position, a few thousandths of a pixel away, whatever the input.
        foreach (int delta in new[] { 120, -60 })
        {
            double x = session.WindowsTouchpadZoom(delta, ruler);
            scale *= Math.Pow(1.2, delta / 120.0);
            Assert.Multiple(() =>
            {
                Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(scale).Within(0.0001));
                Assert.That((session.Content.Offset.X + x) / session.Model.Options.Value.Scale,
                    Is.EqualTo(300 + x).Within(0.001));
                Assert.That(session.Content.Offset.Y, Is.EqualTo(200));
            });
        }
    }

    [AvaloniaTest]
    public async Task Touchpad_pinch_clamps_and_ignores_invalid_magnification()
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, false);
        session.Pinch(1000, ruler: false);
        Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(TimelineOptions.MaxScale));

        for (int i = 0; i < 10 && session.Model.Options.Value.Scale > TimelineOptions.MinScale; i++)
        {
            session.Pinch(-0.99, ruler: false);
        }
        Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(TimelineOptions.MinScale));

        session.ResetOffset();
        foreach (double delta in new[] { -1, -2, double.NaN })
        {
            PointerDeltaEventArgs args = session.Pinch(delta, ruler: false);
            Assert.Multiple(() =>
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(1));
                Assert.That(session.Content.Offset, Is.EqualTo(new Vector(300, 200)));
            });
        }
    }

    private sealed class TimelineSession : IDisposable
    {
        private readonly bool _originalSwap = TestShell.Configuration.EditorConfig.SwapTimelineScrollDirection.Value;
        private readonly TimelineTestHost _host;

        private TimelineSession(TimelineTestHost host, bool swap)
        {
            _host = host;
            TestShell.Configuration.EditorConfig.SwapTimelineScrollDirection.Value = swap;
            Pane = host.View.FindControl<ScrollViewer>("PaneScroll")!;
            ResetOffset();
        }

        public Window Window => _host.Window;
        public TimelineTabViewModel Model => _host.Model;
        public ScrollViewer Content => _host.Content;
        public ScrollViewer Pane { get; }

        public static async Task<TimelineSession> CreateAsync(Func<PointerWheelEventArgs, bool>? detector, bool swap)
        {
            TimelineTestHost host = await TimelineTestHost.CreateAsync(
                "timeline-scroll", MediaTime.FromSeconds(30), scrollDetector: detector);
            return new TimelineSession(host, swap);
        }

        public void ResetOffset()
        {
            Model.Options.Value = Model.Options.Value with { Scale = 1, Offset = new Vector2(300, 200) };
            HeadlessTestHelpers.Render();
            Assert.That(Content.Offset, Is.EqualTo(new Vector(300, 200)));
        }

        public (IInputElement Source, Point Point) HitTarget(bool ruler)
        {
            Control target = ruler ? _host.RulerBar : Content;
            Point point = target.TranslatePoint(new Point(100, ruler ? 4 : 80), _host.Window)!.Value;
            TimelineTestHost.WaitForHitTest(_host.Window, target, point);
            return (_host.Window.InputHitTest(point)!, point);
        }

        public void ScrollWithPlatformInfo(Vector delta, bool ruler, PointerWheelPlatformDeltaInfo platformDeltaInfo)
        {
            (IInputElement source, Point point) = HitTarget(ruler);
            using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            source.RaiseEvent(new PointerWheelEventArgs(
                source, pointer, _host.Window, point, 1, PointerPointProperties.None, KeyModifiers.None, delta)
            {
                PlatformDeltaInfo = platformDeltaInfo
            });
            HeadlessTestHelpers.Render();
        }

        public void Scroll(Vector delta, bool ruler, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            Control target = ruler ? _host.RulerBar : Content;
            Point point = target.TranslatePoint(new Point(100, ruler ? 4 : 80), _host.Window)!.Value;
            _host.Window.MouseWheel(point, delta, modifiers);
            HeadlessTestHelpers.Render();
        }

        public PointerDeltaEventArgs Pinch(double delta, bool ruler)
        {
            Control target = ruler ? _host.RulerBar : Content;
            Point point = target.TranslatePoint(new Point(100, ruler ? 4 : 80), _host.Window)!.Value;
            TimelineTestHost.WaitForHitTest(_host.Window, target, point);
            IInputElement source = _host.Window.InputHitTest(point)!;
            using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var args = new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent,
                source, pointer, _host.Window, point, 1, default, KeyModifiers.None, new Vector(delta, delta));
            source.RaiseEvent(args);
            HeadlessTestHelpers.Render();
            return args;
        }

        // Sends the Ctrl + wheel message that Windows makes from a precision touchpad pinch. The message
        // carries whole screen pixels, so this returns the x in the target where the view saw the pointer.
        public double WindowsTouchpadZoom(int delta, bool ruler)
        {
            Control target = ruler ? _host.RulerBar : Content;
            Point point = target.TranslatePoint(new Point(100, ruler ? 4 : 80), _host.Window)!.Value;
            TimelineTestHost.WaitForHitTest(_host.Window, target, point);
            Assert.That(NativeScrollInput.Windows.ConvertTouchpadZoom(_host.Window, 0x020a,
                NativeScrollInputTests.WheelParam(0x0008, delta), NativeScrollInputTests.ScreenParam(_host.Window, point),
                () => 0x10, _ => false, 1), Is.True);
            HeadlessTestHelpers.Render();
            Point seen = _host.Window.PointToClient(_host.Window.PointToScreen(point));
            return _host.Window.TranslatePoint(seen, target)!.Value.X;
        }

        public void Dispose()
        {
            _host.Dispose();
            TestShell.Configuration.EditorConfig.SwapTimelineScrollDirection.Value = _originalSwap;
        }
    }
}
