using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ElementViewDragCancellationTests
{
    // A failed animation left the clip at the width of the drag, which the model rounded off to a frame.
    [AvaloniaTest]
    public async Task GroupResize_ShowsTheModelWhenAnAnimationFails()
    {
        bool originalRipple = TestShell.Configuration.EditorConfig.IsRippleEnabled.Value;
        bool originalSnap = TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value;
        TestShell.Configuration.EditorConfig.IsRippleEnabled.Value = false;
        TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = false;
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (_, ElementViewModel[] elements) = await OpenElements(grouped: true);
            TimelineTabViewModel timeline = elements[0].Timeline;
            view = new TimelineTabView { DataContext = timeline };
            window = new Window
            {
                Content = view,
                Width = 1200,
                Height = 420,
            };
            window.Show();
            HeadlessTestHelpers.Render(5);
            Border border = view.GetVisualDescendants()
                .OfType<ElementView>()
                .Single(v => ReferenceEquals(v.DataContext, elements[0]))
                .FindControl<Border>("border")!;
            ElementViewModel failing = elements[1];
            failing.AnimationRequested = (_, _) => throw new InvalidOperationException("The animation failed.");
            float scale = timeline.Options.Value.Scale;
            Point press = border
                .TranslatePoint(new Point(border.Bounds.Width - 2, border.Bounds.Height / 2), window)!
                .Value;
            // Between two frames, which the commit rounds off.
            Point release = press + new Vector(MediaTime.FromSeconds(0.51).TimeToPixel(scale), 0);
            TimelineTestHost.WaitForHitTest(window, border, press);

            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(release, RawInputModifiers.LeftMouseButton);
            Assert.That(failing.Width.Value, Is.Not.EqualTo(MediaTime.FromSeconds(0.5).TimeToPixel(scale)));
            window.MouseUp(release, MouseButton.Left);

            // After the animation of the other clip ends.
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                Math.Abs(failing.Width.Value - failing.Model.Length.Value.TimeToPixel(scale)) < 0.01
            );
        }
        finally
        {
            TestShell.Configuration.EditorConfig.IsRippleEnabled.Value = originalRipple;
            TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = originalSnap;
            TimelineTestHost.Close(view, window);
        }
    }

    [AvaloniaTest]
    [TestCase("left", false, false)]
    [TestCase("right", false, false)]
    [TestCase("move", false, false)]
    [TestCase("duplicate", false, false)]
    [TestCase("left", true, false)]
    [TestCase("right", true, false)]
    [TestCase("move", true, false)]
    [TestCase("duplicate", true, false)]
    [TestCase("right", false, true)]
    [TestCase("move", false, true)]
    public async Task CaptureLost_ConfirmsTheDragWhereItReached(string kind, bool grouped, bool snapping)
    {
        bool originalRipple = TestShell.Configuration.EditorConfig.IsRippleEnabled.Value;
        bool originalSnap = TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value;
        TestShell.Configuration.EditorConfig.IsRippleEnabled.Value = false;
        TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = snapping;
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, ElementViewModel[] elements) = await OpenElements(grouped);
            TimelineTabViewModel timeline = elements[0].Timeline;
            if (snapping)
                elements[0].Scene.Duration.Value = MediaTime.FromSeconds(kind == "right" ? 4.5 : 5);
            view = new TimelineTabView { DataContext = timeline };
            window = new Window
            {
                Content = view,
                Width = 1200,
                Height = 420,
            };
            window.Show();
            HeadlessTestHelpers.Render(5);

            ElementView element = view.GetVisualDescendants()
                .OfType<ElementView>()
                .Single(v => ReferenceEquals(v.DataContext, elements[0]));
            Border border = element.FindControl<Border>("border")!;
            var initial = elements
                .Select(vm =>
                    (Start: vm.Model.Start.Value, Length: vm.Model.Length.Value, ZIndex: vm.Model.ZIndex.Value)
                )
                .ToArray();
            int childCount = view.TimelinePanel.Children.Count;
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            IPointer? pointer = null;
            border.AddHandler(
                InputElement.PointerPressedEvent,
                (_, e) => pointer = e.Pointer,
                RoutingStrategies.Bubble,
                handledEventsToo: true
            );

            double x = kind switch
            {
                "left" => 2,
                "right" => border.Bounds.Width - 2,
                _ => border.Bounds.Width / 2,
            };
            Point press = border.TranslatePoint(new Point(x, border.Bounds.Height / 2), window)!.Value;
            float scale = timeline.Options.Value.Scale;
            var delta = new Vector(
                MediaTime
                    .FromSeconds(
                        kind == "left" ? -0.5
                        : kind == "right" ? 0.5
                        : 3
                    )
                    .TimeToPixel(scale),
                kind is "move" or "duplicate" ? FrameNumberHelper.LayerHeight : 0
            );
            Point release = press + delta;
            RawInputModifiers modifiers = kind == "duplicate" ? RawInputModifiers.Alt : RawInputModifiers.None;

            DragToPreview();
            var overlay = view.FindControl<TimelineOverlay>("overlay")!;
            if (kind != "duplicate")
                Assert.That(overlay.DragReadout, Is.Not.Null);
            Assert.That(pointer, Is.Not.Null, "The actual input event must reach the clip.");
            foreach (ElementViewModel vm in elements)
            {
                if (kind is "left" or "right")
                    Assert.That(vm.Width.Value, Is.Not.EqualTo(vm.Model.Length.Value.TimeToPixel(scale)));
                else
                    Assert.That(vm.BorderMargin.Value.Left, Is.Not.EqualTo(vm.Model.Start.Value.TimeToPixel(scale)));
            }
            if (kind == "duplicate")
                Assert.That(
                    view.TimelinePanel.Children.Count,
                    Is.GreaterThan(childCount),
                    "The duplicate preview must include ghosts."
                );
            if (snapping)
            {
                Assert.That(
                    timeline.SnapBarPosition.Value,
                    Is.Not.Null,
                    "The drag must display a real snap guide before cancellation."
                );
                if (kind == "move")
                    Assert.That(timeline.SnapBarPosition.Value, Is.EqualTo(elements[0].BorderMargin.Value.Left));
            }

            // Cover both platform-style release and capture stolen by another control.
            pointer!.Capture(grouped ? view.FindControl<Border>("RulerBar") : null);
            HeadlessTestHelpers.Settle(4);
            AssertDraggedState();
            Assert.Multiple(() =>
            {
                // Scope controls can be virtualized. Check the visible clips and ghost cleanup directly.
                Assert.That(
                    view.TimelinePanel.Children.OfType<ElementView>()
                        .Select(v => ((ElementViewModel)v.DataContext!).Model),
                    Is.EquivalentTo(elements[0].Scene.Children)
                );
                Assert.That(
                    view.TimelinePanel.Children.OfType<Border>(),
                    Is.Empty,
                    "No duplicate preview ghost may remain after the drag ends."
                );
                Assert.That(timeline.SnapBarPosition.Value, Is.Null);
                Assert.That(overlay.DragReadout, Is.Null);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
                Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
                Assert.That(editor.HistoryManager.IsEditing, Is.False);
            });

            // The release that follows changes nothing more.
            pointer.Capture(null);
            window.MouseUp(release, MouseButton.Left, modifiers);
            HeadlessTestHelpers.Settle(4);
            AssertDraggedState();
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            await Task.Delay(300);
            HeadlessTestHelpers.Render(5);
            foreach (ElementViewModel vm in elements)
                AssertVisualMatchesModel(vm);

            void AssertDraggedState()
            {
                for (int i = 0; i < elements.Length; i++)
                {
                    Element model = elements[i].Model;
                    Assert.Multiple(() =>
                    {
                        Assert.That(
                            model.Start.Value,
                            Is.EqualTo(
                                initial[i].Start
                                    + MediaTime.FromSeconds(
                                        kind == "left" ? -0.5
                                        : kind == "move" ? 3
                                        : 0
                                    )
                            )
                        );
                        Assert.That(
                            model.Length.Value,
                            Is.EqualTo(initial[i].Length + MediaTime.FromSeconds(kind is "left" or "right" ? 0.5 : 0))
                        );
                        Assert.That(model.ZIndex.Value, Is.EqualTo(initial[i].ZIndex + (kind == "move" ? 1 : 0)));
                    });
                }
                Assert.That(
                    elements[0].Scene.Children.Count,
                    Is.EqualTo(elements.Length * (kind == "duplicate" ? 2 : 1))
                );
                if (kind == "duplicate")
                {
                    Element[] copies = elements[0].Scene.Children.Except(elements.Select(vm => vm.Model)).ToArray();
                    Assert.That(copies.Select(copy => copy.Start.Value), Is.All.EqualTo(MediaTime.FromSeconds(5)));
                    Assert.That(
                        copies.Select(copy => copy.ZIndex.Value).Order(),
                        Is.EqualTo(initial.Select(item => item.ZIndex + 1).Order())
                    );
                }
            }

            void DragToPreview()
            {
                window.MouseMove(press, modifiers);
                window.MouseDown(press, MouseButton.Left, modifiers);
                window.MouseMove(release, modifiers | RawInputModifiers.LeftMouseButton);
                HeadlessTestHelpers.Render(5);
            }
        }
        finally
        {
            TimelineTestHost.Close(view, window);
            TestShell.Configuration.EditorConfig.IsRippleEnabled.Value = originalRipple;
            TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = originalSnap;
        }
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.Control)]
    [TestCase(RawInputModifiers.Shift)]
    public async Task CaptureLost_ModifierDrag_MovesTheSelectionAndKeepsTheUnselectedPressedClip(
        RawInputModifiers modifiers
    )
    {
        bool originalSnap = TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value;
        TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = false;
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, ElementViewModel[] elements) = await OpenElements(grouped: false, count: 2);
            ElementViewModel selected = elements[0];
            ElementViewModel pressed = elements[1];
            TimelineTabViewModel timeline = pressed.Timeline;
            timeline.ClearSelected();
            timeline.SelectElement(selected);
            Assert.That(pressed.GetGroupOrSelectedElements(), Does.Not.Contain(pressed));
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            view = new TimelineTabView { DataContext = timeline };
            window = new Window
            {
                Content = view,
                Width = 1200,
                Height = 420,
            };
            window.Show();
            HeadlessTestHelpers.Render(5);
            ElementView element = view.GetVisualDescendants()
                .OfType<ElementView>()
                .Single(v => ReferenceEquals(v.DataContext, pressed));
            Border border = element.FindControl<Border>("border")!;
            IPointer? pointer = null;
            border.AddHandler(
                InputElement.PointerPressedEvent,
                (_, e) => pointer = e.Pointer,
                RoutingStrategies.Bubble,
                handledEventsToo: true
            );
            Point press = border
                .TranslatePoint(new Point(border.Bounds.Width / 2, border.Bounds.Height / 2), window)!
                .Value;
            Point release = press + new Vector(MediaTime.FromSeconds(3).TimeToPixel(timeline.Options.Value.Scale), 0);
            window.MouseMove(press, modifiers);
            window.MouseDown(press, MouseButton.Left, modifiers);
            window.MouseMove(release, modifiers | RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render(5);
            Assert.That(pointer, Is.Not.Null);
            Assert.That(
                timeline.SelectedElements,
                Is.EqualTo(new[] { selected }),
                "Modifier drag must leave the pressed clip unselected."
            );
            foreach (ElementViewModel vm in elements)
                Assert.That(
                    vm.BorderMargin.Value.Left,
                    Is.Not.EqualTo(vm.Model.Start.Value.TimeToPixel(timeline.Options.Value.Scale))
                );

            pointer!.Capture(null);
            HeadlessTestHelpers.Settle(4);
            await Task.Delay(300);
            HeadlessTestHelpers.Render(5);
            foreach (ElementViewModel vm in elements)
                AssertVisualMatchesModel(vm);
            Assert.Multiple(() =>
            {
                Assert.That(selected.Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(pressed.Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
                Assert.That(elements.Select(vm => vm.Model.ZIndex.Value), Is.EqualTo(new[] { 0, 1 }));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
                Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
            });
            window.MouseUp(new Point(5, 5), MouseButton.Left);
            Point hover = border
                .TranslatePoint(new Point(border.Bounds.Width / 2, border.Bounds.Height / 2), window)!
                .Value;
            window.MouseMove(hover);
            HeadlessTestHelpers.Render(5);
            foreach (ElementViewModel vm in elements)
                AssertVisualMatchesModel(vm);
        }
        finally
        {
            TimelineTestHost.Close(view, window);
            TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = originalSnap;
        }
    }

    public enum DragEnd
    {
        Escape,
        Undo,
        Playback,
    }

    [AvaloniaTest]
    [TestCase(DragEnd.Escape)]
    [TestCase(DragEnd.Undo)]
    [TestCase(DragEnd.Playback)]
    public async Task Escape_and_Undo_cancel_the_drag_and_playback_start_confirms_it(DragEnd end)
    {
        bool originalSnap = TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value;
        TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = false;
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, ElementViewModel[] elements) = await OpenElements(grouped: false);
            ElementViewModel clip = elements[0];
            TimelineTabViewModel timeline = clip.Timeline;
            editor.HistoryManager.ExecuteInTransaction(() => clip.Model.Name.Value = "earlier", "Earlier");
            int undoCount = editor.HistoryManager.UndoCount;
            view = new TimelineTabView { DataContext = timeline };
            window = new Window
            {
                Content = view,
                Width = 1200,
                Height = 420,
            };
            window.Show();
            HeadlessTestHelpers.Render(5);
            Border border = view.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
            Point press = border
                .TranslatePoint(new Point(border.Bounds.Width / 2, border.Bounds.Height / 2), window)!
                .Value;
            Point moved = press + new Vector(MediaTime.FromSeconds(3).TimeToPixel(timeline.Options.Value.Scale), 0);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render(5);
            Assert.That(editor.HistoryManager.IsEditing, Is.True, "The drag must hold an edit session.");

            switch (end)
            {
                case DragEnd.Escape:
                    window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                    window.KeyRelease(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
                    break;
                case DragEnd.Undo:
                    Assert.That(await editor.UndoAsync(), Is.True);
                    break;
                case DragEnd.Playback:
                    editor.Player.IsPlaying.Value = true;
                    break;
            }

            HeadlessTestHelpers.Settle(4);
            if (end == DragEnd.Playback)
                editor.Player.IsPlaying.Value = false;
            window.MouseUp(moved, MouseButton.Left);
            HeadlessTestHelpers.Settle(4);
            await Task.Delay(300);
            HeadlessTestHelpers.Render(5);

            bool confirmed = end == DragEnd.Playback;
            Assert.Multiple(() =>
            {
                Assert.That(clip.Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(confirmed ? 5 : 2)));
                Assert.That(
                    clip.Model.Name.Value,
                    Is.EqualTo("earlier"),
                    "Undo during the drag leaves earlier history alone."
                );
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + (confirmed ? 1 : 0)));
                Assert.That(editor.HistoryManager.IsEditing, Is.False);
            });
            AssertVisualMatchesModel(clip);
        }
        finally
        {
            TimelineTestHost.Close(view, window);
            TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = originalSnap;
        }
    }

    // The delete takes the clip's view off the screen, which ends the drag's edit session while the delete runs.
    [AvaloniaTest]
    public async Task DeletingAClipDuringItsDrag_DeletesItAndEndsTheDrag()
    {
        bool originalSnap = TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value;
        TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = false;
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, ElementViewModel[] elements) = await OpenElements(grouped: false);
            ElementViewModel clip = elements[0];
            TimelineTabViewModel timeline = clip.Timeline;
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            view = new TimelineTabView { DataContext = timeline };
            window = new Window
            {
                Content = view,
                Width = 1200,
                Height = 420,
            };
            window.Show();
            HeadlessTestHelpers.Render(5);
            Border border = view.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
            Point press = border
                .TranslatePoint(new Point(border.Bounds.Width / 2, border.Bounds.Height / 2), window)!
                .Value;
            Point moved = press + new Vector(MediaTime.FromSeconds(3).TimeToPixel(timeline.Options.Value.Scale), 0);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render(5);
            Assert.That(editor.HistoryManager.IsEditing, Is.True, "The drag must hold an edit session.");

            clip.Delete.Execute();
            HeadlessTestHelpers.Settle(4);
            window.MouseUp(moved, MouseButton.Left);
            HeadlessTestHelpers.Settle(4);

            Assert.Multiple(() =>
            {
                Assert.That(editor.Scene.Children, Is.Empty);
                Assert.That(editor.HistoryManager.IsEditing, Is.False);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            });
            Assert.That(await editor.UndoAsync(), Is.True);
            Assert.That(editor.Scene.Children.Single().Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        }
        finally
        {
            TimelineTestHost.Close(view, window);
            TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = originalSnap;
        }
    }

    private static async Task<(EditViewModel Editor, ElementViewModel[] Elements)> OpenElements(
        bool grouped,
        int count = 1
    )
    {
        ElementDescription[] descriptions = Enumerable
            .Range(0, grouped ? 2 : count)
            .Select(layer => new ElementDescription(
                MediaTime.FromSeconds(2),
                MediaTime.FromSeconds(2),
                layer,
                new ElementSource.EngineObject(() => new RectShape())
            ))
            .ToArray();
        (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
            $"element-drag-cancel-{Guid.NewGuid():N}",
            descriptions
        );
        ElementViewModel[] elements = editor
            .Scene.Children.OrderBy(model => model.ZIndex.Value)
            .Select(model => timeline.GetViewModelFor(model)!)
            .ToArray();
        timeline.ClearSelected();
        foreach (ElementViewModel vm in elements)
            timeline.SelectElement(vm);
        if (grouped)
            elements[0].GroupSelectedElements.Execute();
        HeadlessTestHelpers.Settle();
        return (editor, elements);
    }

    private static void AssertVisualMatchesModel(ElementViewModel vm)
    {
        float scale = vm.Timeline.Options.Value.Scale;
        Assert.Multiple(() =>
        {
            Assert.That(vm.BorderMargin.Value.Left, Is.EqualTo(vm.Model.Start.Value.TimeToPixel(scale)).Within(0.0001));
            Assert.That(vm.Width.Value, Is.EqualTo(vm.Model.Length.Value.TimeToPixel(scale)).Within(0.0001));
            Assert.That(
                vm.Margin.Value.Top,
                Is.EqualTo(vm.Timeline.CalculateLayerTop(vm.Model.ZIndex.Value)).Within(0.0001)
            );
        });
    }
}
