using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using BtlPoint = Beutl.Graphics.Point;

namespace Beutl.HeadlessUITests;

// Markers pinned to points of the frame: the pins over the preview, which a drag moves, and Add marker here.
[TestFixture, NonParallelizable]
public class PreviewMarkerPinTests
{
    [AvaloniaTest]
    public async Task A_pin_shows_over_the_preview_only_on_its_frame_and_a_drag_moves_it_across_the_frame()
    {
        TestGpu.RequireAnyDevice();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("preview-pin", 640, 360);
        var marker = new SceneMarker(MediaTime.FromSeconds(1), "look here", Colors.Red)
        {
            Position = { Value = new BtlPoint(320, 180) }
        };
        scene.Markers.Add(marker);
        var history = (HistoryManager)editor.GetService(typeof(HistoryManager))!;
        history.Commit("Add pin");
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;

        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render();
            await RenderPreview(editor);
            PreviewMarkerOverlay overlay = view.markerOverlay;
            Assert.That(overlay.Bounds.Width, Is.EqualTo(view.image.Bounds.Width).Within(0.5));
            Assert.That(overlay.ShownMarkers, Is.Empty, "the pin's frame is not shown");

            clock.Seek(MediaTime.FromSeconds(1));
            HeadlessTestHelpers.Settle();
            await RenderPreview(editor);
            Assert.That(overlay.ShownMarkers, Is.EqualTo(new[] { marker }));
            Rect head = overlay.GetHeadBounds(marker)!.Value;
            // Left of the white dot in the middle of the head.
            Point fill = overlay.TranslatePoint(head.Center - new Vector(head.Width * 0.3, 0), window)!.Value;
            using (WriteableBitmap frame = window.CaptureRenderedFrame()!)
            {
                (int r, int g, int b) = HeadlessTestHelpers.ReadPixel(
                    frame, new Avalonia.PixelPoint((int)Math.Round(fill.X), (int)Math.Round(fill.Y)));
                Assert.Multiple(() =>
                {
                    Assert.That(r, Is.EqualTo(255).Within(8), "the pin is filled with the marker's red");
                    Assert.That(g, Is.EqualTo(0).Within(8));
                    Assert.That(b, Is.EqualTo(0).Within(8));
                });
            }

            HeadlessCapture.SaveIfRequested(window, nameof(PreviewMarkerPinTests), "preview-pin");

            double scale = overlay.Bounds.Width / 640;
            Point press = overlay.TranslatePoint(head.Center, window)!.Value;
            Point drop = press + new Vector(50, 30);
            TimelineTestHost.WaitForHitTest(window, view.framePanel, press);
            int undoCount = history.UndoCount;
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(drop, RawInputModifiers.LeftMouseButton);
            window.MouseUp(drop, MouseButton.Left);
            HeadlessTestHelpers.Settle();

            BtlPoint moved = marker.Position.Value!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(moved.X, Is.EqualTo(320 + 50 / scale).Within(0.5));
                Assert.That(moved.Y, Is.EqualTo(180 + 30 / scale).Within(0.5));
                Assert.That(history.UndoCount, Is.EqualTo(undoCount + 1));
            });

            history.Undo();
            Assert.That(marker.Position.Value, Is.EqualTo(new BtlPoint(320, 180)));
        }
        finally
        {
            foreach (Popup open in window.OpenedPopups.ToArray()) open.Close();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Add_marker_here_pins_a_marker_where_the_menu_opened_and_toggle_marker_leaves_it_alone()
    {
        TestGpu.RequireAnyDevice();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("preview-pin-menu", 640, 360);
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render();
            await RenderPreview(editor);
            Point at = view.image.TranslatePoint(
                new Point(view.image.Bounds.Width * 0.25, view.image.Bounds.Height * 0.75), window)!.Value;
            TimelineTestHost.WaitForHitTest(window, view.framePanel, at);
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            HeadlessTestHelpers.Render(3);

            var menu = (FAMenuFlyout)view.framePanel.ContextFlyout!;
            FAMenuFlyoutItem add = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.AddMarkerHere);
            Assert.That(add.IsEnabled, Is.True);
            add.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            menu.Hide();
            HeadlessTestHelpers.Render(3);

            SceneMarker pin = scene.Markers.Single();
            Assert.Multiple(() =>
            {
                Assert.That(pin.Position.Value!.Value.X, Is.EqualTo(160).Within(0.5));
                Assert.That(pin.Position.Value!.Value.Y, Is.EqualTo(270).Within(0.5));
                Assert.That(pin.Time.Value, Is.EqualTo(MediaTime.Zero));
                Assert.That(view.markerOverlay.ShownMarkers, Is.EqualTo(new[] { pin }));
                Assert.That(window.OpenedPopups.Any(open => open.Child is DraggablePickerFlyoutPresenter), Is.True,
                    "the new marker's editor opens");
            });
            foreach (Popup open in window.OpenedPopups.ToArray()) open.Close();
            HeadlessTestHelpers.Render(2);

            // Toggle marker adds and removes a marker of the frame's time and never the pin on the same frame.
            editor.ToggleMarkerAtCurrentTime();
            Assert.That(scene.Markers, Has.Count.EqualTo(2));
            editor.ToggleMarkerAtCurrentTime();
            Assert.That(scene.Markers, Is.EqualTo(new[] { pin }));

            // A right click on the pin opens the menu of the marker in place of the frame's.
            editor.Player.IsMoveMode.Value = true;
            Point onPin = view.markerOverlay.TranslatePoint(view.markerOverlay.GetHeadBounds(pin)!.Value.Center, window)!.Value;
            // The frame-only view hides the pins, so that its own menu opens there.
            editor.Player.IsFrameOnlyView.Value = true;
            Assert.That(OpenMenu().Select(item => item.Text), Has.No.Member(Strings.EditMenu));
            menu.Hide();
            editor.Player.IsFrameOnlyView.Value = false;
            HeadlessTestHelpers.Render(3);
            FAMenuFlyoutItem[] items = OpenMenu();
            Assert.That(items.Select(item => item.Text), Is.EqualTo(new[] { Strings.EditMenu, Strings.Delete }));
            HeadlessTestHelpers.Click(items[1], move: true);
            HeadlessTestHelpers.Render(2);
            Assert.That(scene.Markers, Is.Empty);

            FAMenuFlyoutItem[] OpenMenu()
            {
                window.MouseMove(onPin);
                window.MouseDown(onPin, MouseButton.Right);
                window.MouseUp(onPin, MouseButton.Right);
                HeadlessTestHelpers.Render(3);
                return [.. window.OpenedPopups.SelectMany(open => open.Child!.GetVisualDescendants().OfType<FAMenuFlyoutItem>())];
            }
        }
        finally
        {
            foreach (Popup open in window.OpenedPopups.ToArray()) open.Close();
            window.Close();
        }
    }

    private static async Task RenderPreview(EditViewModel editor)
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable subscription = editor.Player.AfterRendered
            .Take(1)
            .Subscribe(_ => rendered.TrySetResult());
        editor.Player.QueuePreviewRender();
        await rendered.Task.WaitAsync(TestLimits.Hang);
        HeadlessTestHelpers.Render();
    }
}
