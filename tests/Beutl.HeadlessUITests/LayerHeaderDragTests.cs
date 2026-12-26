using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class LayerHeaderDragTests
{
    public enum DragEnd
    {
        CaptureLoss,
        Playback,
        Escape,
        Undo,
    }

    [AvaloniaTest]
    public async Task A_drag_moves_the_clips_off_screen_without_making_view_models_for_them()
    {
        ElementSource rect = new ElementSource.EngineObject(() => new RectShape());
        (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
            "layer-header-drag-off-screen",
            [
                new ElementDescription(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0, rect),
                new ElementDescription(MediaTime.FromSeconds(8000), MediaTime.FromSeconds(2), 0, rect),
                new ElementDescription(MediaTime.FromSeconds(9000), MediaTime.FromSeconds(2), 0, rect),
            ]
        );
        Element near = editor.Scene.Children.Single(clip => clip.Start.Value == MediaTime.FromSeconds(1));
        Element far = editor.Scene.Children.Single(clip => clip.Start.Value == MediaTime.FromSeconds(8000));
        Element farther = editor.Scene.Children.Single(clip => clip.Start.Value == MediaTime.FromSeconds(9000));
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 960,
            Height = 420,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            LayerHeader header = view.GetVisualDescendants()
                .OfType<LayerHeader>()
                .First(h => h.DataContext is LayerHeaderViewModel { Number: 0 });
            Border handle = header.FindControl<Border>("border")!;
            Point press = handle
                .TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!
                .Value;
            Point moved = press + new Vector(0, 2 * FrameNumberHelper.LayerHeight);
            TimelineTestHost.WaitForHitTest(window, handle, press);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);

            ElementViewModel nearModel = timeline.FindViewModelFor(near)!;
            Assert.Multiple(() =>
            {
                Assert.That(
                    nearModel.Margin.Value.Top,
                    Is.GreaterThan(timeline.CalculateLayerTop(0)),
                    "the clip on screen"
                );
                Assert.That(timeline.FindViewModelFor(far), Is.Null);
                Assert.That(timeline.FindViewModelFor(farther), Is.Null);
            });

            // A clip that comes on screen during the drag joins it.
            ElementViewModel farModel = timeline.GetViewModelFor(far)!;
            window.MouseMove(moved + new Vector(0, 1), RawInputModifiers.LeftMouseButton);
            Assert.That(farModel.Margin.Value.Top, Is.EqualTo(nearModel.Margin.Value.Top));

            window.MouseUp(moved, MouseButton.Left);
            HeadlessTestHelpers.Settle(4);

            Assert.Multiple(() =>
            {
                Assert.That(near.ZIndex.Value, Is.EqualTo(2));
                Assert.That(far.ZIndex.Value, Is.EqualTo(2));
                Assert.That(farther.ZIndex.Value, Is.EqualTo(2));
                Assert.That(timeline.FindViewModelFor(farther), Is.Null);
            });
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }
    }

    [AvaloniaTest]
    public async Task A_clip_too_narrow_for_a_view_model_follows_the_drag_while_on_screen()
    {
        (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
            "layer-header-drag-narrow",
            [
                new ElementDescription(
                    MediaTime.FromSeconds(1),
                    MediaTime.FromSeconds(0.005),
                    0,
                    new ElementSource.EngineObject(() => new RectShape())
                ),
            ]
        );
        Element narrow = editor.Scene.Children.Single();
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 960,
            Height = 420,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            Assert.That(timeline.FindViewModelFor(narrow), Is.Null);
            LayerHeader header = view.GetVisualDescendants()
                .OfType<LayerHeader>()
                .First(h => h.DataContext is LayerHeaderViewModel { Number: 0 });
            Border handle = header.FindControl<Border>("border")!;
            Point press = handle
                .TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!
                .Value;
            Point moved = press + new Vector(0, 2 * FrameNumberHelper.LayerHeight);
            TimelineTestHost.WaitForHitTest(window, handle, press);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);

            Assert.That(
                timeline.FindViewModelFor(narrow)?.Margin.Value.Top,
                Is.GreaterThan(timeline.CalculateLayerTop(0))
            );

            window.MouseUp(moved, MouseButton.Left);
            HeadlessTestHelpers.Settle(4);
            Assert.That(narrow.ZIndex.Value, Is.EqualTo(2));
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }
    }

    [AvaloniaTest]
    [TestCase(DragEnd.CaptureLoss)]
    [TestCase(DragEnd.Playback)]
    [TestCase(DragEnd.Escape)]
    [TestCase(DragEnd.Undo)]
    public async Task Capture_loss_and_playback_move_the_layer_and_Escape_and_Undo_put_it_back(DragEnd end)
    {
        (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
            $"layer-header-drag-{end}",
            [
                new ElementDescription(
                    MediaTime.FromSeconds(1),
                    MediaTime.FromSeconds(2),
                    0,
                    new ElementSource.EngineObject(() => new RectShape())
                ),
            ]
        );
        Element clip = editor.Scene.Children.Single();
        editor.HistoryManager.ExecuteInTransaction(() => clip.Name.Value = "earlier", "Earlier");
        int undoCount = editor.HistoryManager.UndoCount;
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 960,
            Height = 420,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            LayerHeader header = view.GetVisualDescendants()
                .OfType<LayerHeader>()
                .First(h => h.DataContext is LayerHeaderViewModel { Number: 0 });
            var headerModel = (LayerHeaderViewModel)header.DataContext!;
            Border handle = header.FindControl<Border>("border")!;
            IPointer? pointer = null;
            handle.AddHandler(
                InputElement.PointerPressedEvent,
                (_, e) => pointer = e.Pointer,
                RoutingStrategies.Bubble,
                handledEventsToo: true
            );
            Point press = handle
                .TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!
                .Value;
            Point moved = press + new Vector(0, 2 * FrameNumberHelper.LayerHeight);
            TimelineTestHost.WaitForHitTest(window, handle, press);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render(3);
            Assert.That(editor.HistoryManager.IsEditing, Is.True, "The drag must hold an edit session.");

            switch (end)
            {
                case DragEnd.CaptureLoss:
                    pointer!.Capture(null);
                    break;
                case DragEnd.Playback:
                    editor.Player.IsPlaying.Value = true;
                    HeadlessTestHelpers.Settle();
                    editor.Player.IsPlaying.Value = false;
                    break;
                case DragEnd.Escape:
                    window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                    window.KeyRelease(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                    break;
                case DragEnd.Undo:
                    Assert.That(await editor.UndoAsync(), Is.True);
                    break;
            }

            HeadlessTestHelpers.Settle(4);
            Assert.That(editor.HistoryManager.IsEditing, Is.False, "The end closes the session before any release.");
            // The pointer no longer holds the header, so a further move or release changes nothing.
            Point further = moved + new Vector(0, FrameNumberHelper.LayerHeight);
            window.MouseMove(further, RawInputModifiers.LeftMouseButton);
            window.MouseUp(further, MouseButton.Left);
            HeadlessTestHelpers.Settle(4);

            bool moves = end is DragEnd.CaptureLoss or DragEnd.Playback;
            Assert.Multiple(() =>
            {
                Assert.That(clip.ZIndex.Value, Is.EqualTo(moves ? 2 : 0));
                Assert.That(
                    clip.Name.Value,
                    Is.EqualTo("earlier"),
                    "Undo during the drag leaves earlier history alone."
                );
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + (moves ? 1 : 0)));
                Assert.That(editor.HistoryManager.IsEditing, Is.False);
                Assert.That(headerModel.PosY.Value, Is.Zero);
            });
            if (!moves)
            {
                ElementViewModel clipModel = timeline.GetViewModelFor(clip)!;
                Assert.That(clipModel.Margin.Value.Top, Is.EqualTo(timeline.CalculateLayerTop(0)).Within(0.0001));
            }
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }
    }

    // A drag released on the row it started from moves nothing, and puts the clips back on the row as well as the header
    // (#4023).
    [AvaloniaTest]
    public async Task A_drag_released_on_its_own_row_puts_the_clips_back_on_it()
    {
        (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
            "layer-header-drag-same-row",
            [
                new ElementDescription(
                    MediaTime.FromSeconds(1),
                    MediaTime.FromSeconds(2),
                    0,
                    new ElementSource.EngineObject(() => new RectShape())
                ),
            ]
        );
        Element clip = editor.Scene.Children.Single();
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 960,
            Height = 420,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            LayerHeader header = view.GetVisualDescendants()
                .OfType<LayerHeader>()
                .First(h => h.DataContext is LayerHeaderViewModel { Number: 0 });
            var headerModel = (LayerHeaderViewModel)header.DataContext!;
            Border handle = header.FindControl<Border>("border")!;
            Point press = handle
                .TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!
                .Value;
            Point moved = press + new Vector(0, FrameNumberHelper.LayerHeight / 4);
            TimelineTestHost.WaitForHitTest(window, handle, press);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render(3);
            ElementViewModel clipModel = timeline.GetViewModelFor(clip)!;
            Assert.That(
                clipModel.Margin.Value.Top,
                Is.GreaterThan(timeline.CalculateLayerTop(0)),
                "The clip follows the drag."
            );

            window.MouseUp(moved, MouseButton.Left);
            HeadlessTestHelpers.Settle(4);

            Assert.Multiple(() =>
            {
                Assert.That(clip.ZIndex.Value, Is.Zero);
                Assert.That(headerModel.PosY.Value, Is.Zero);
                Assert.That(clipModel.Margin.Value.Top, Is.EqualTo(timeline.CalculateLayerTop(0)).Within(0.0001));
            });
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }
    }

    // A name typed into a header names the layer on its row, so a header drag takes the name along with that layer,
    // whether Enter or the drag ended the edit and whichever header is dragged. Undo takes back the move and then the
    // name. Dragging row 0 to row 2 moves the layer on row 1 up to row 0.
    [AvaloniaTest]
    [TestCase(0, true, 2)]
    [TestCase(0, false, 2)]
    [TestCase(1, false, 0)]
    public async Task A_name_typed_into_a_header_moves_with_its_layer(int typedRow, bool pressEnter, int movedRow)
    {
        ElementSource rect = new ElementSource.EngineObject(() => new RectShape());
        (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
            $"layer-header-rename-{typedRow}-{pressEnter}",
            [
                new ElementDescription(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0, rect),
                new ElementDescription(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 1, rect),
                new ElementDescription(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 2, rect),
            ]
        );
        Element namedClip = editor.Scene.Children.Single(clip => clip.ZIndex.Value == typedRow);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 960,
            Height = 420,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            TextBox nameBox = FindHeader(view, typedRow).FindControl<TextBox>("NameTextBox")!;
            Point box = nameBox
                .TranslatePoint(new Point(nameBox.Bounds.Width / 2, nameBox.Bounds.Height / 2), window)!
                .Value;
            TimelineTestHost.WaitForHitTest(window, nameBox, box);
            window.MouseDown(box, MouseButton.Left);
            window.MouseUp(box, MouseButton.Left);
            Assert.That(nameBox.IsFocused, Is.True);
            nameBox.SelectAll();
            window.KeyTextInput("Background");
            if (pressEnter)
            {
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Assert.That(
                    editor.Scene.Layers.Select(layer => layer.Name.Value),
                    Is.EqualTo(new[] { "Background" }),
                    "Enter saves the name."
                );
            }

            Border handle = FindHeader(view, 0).FindControl<Border>("border")!;
            Point press = handle
                .TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!
                .Value;
            Point moved = press + new Vector(0, 2 * FrameNumberHelper.LayerHeight);
            TimelineTestHost.WaitForHitTest(window, handle, press);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            window.MouseUp(moved, MouseButton.Left);
            HeadlessTestHelpers.Settle(4);

            Assert.That(namedClip.ZIndex.Value, Is.EqualTo(movedRow));
            AssertNames(view, editor.Scene, namedRow: movedRow);

            Assert.That(await editor.UndoAsync(), Is.True, "undo the move");
            HeadlessTestHelpers.Settle(4);
            AssertNames(view, editor.Scene, namedRow: typedRow);

            Assert.That(await editor.UndoAsync(), Is.True, "undo the name");
            HeadlessTestHelpers.Settle(4);
            AssertNames(view, editor.Scene, namedRow: null);
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }
    }

    private static LayerHeader FindHeader(TimelineTabView view, int row) =>
        view.GetVisualDescendants()
            .OfType<LayerHeader>()
            .First(header => header.DataContext is LayerHeaderViewModel model && model.Number == row);

    // What the name boxes of the first three rows show, and the row of the layer that holds the name.
    private static void AssertNames(TimelineTabView view, Scene scene, int? namedRow)
    {
        Assert.Multiple(() =>
        {
            for (int row = 0; row < 3; row++)
            {
                Assert.That(
                    FindHeader(view, row).FindControl<TextBox>("NameTextBox")!.Text,
                    Is.EqualTo(row == namedRow ? "Background" : $"{row}"),
                    $"the name on row {row}"
                );
            }

            Assert.That(
                scene.Layers.Where(layer => layer.Name.Value == "Background").Select(layer => layer.ZIndex.Value),
                namedRow is { } named ? Is.EqualTo(new[] { named }) : Is.Empty,
                "the row of the layer with the name"
            );
        });
    }
}
