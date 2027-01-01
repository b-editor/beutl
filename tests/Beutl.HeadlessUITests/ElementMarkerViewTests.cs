using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Markers on a clip: the pins along its top edge, which edit and move them, and adding one from the clip's menu.
[TestFixture, NonParallelizable]
public class ElementMarkerViewTests
{
    [AvaloniaTest]
    public async Task A_pin_on_the_clip_edits_its_marker_on_a_click_and_moves_it_along_the_clip_on_a_drag()
    {
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
                "clip-marker-pin", [new(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4), 0,
                    new ElementSource.EngineObject(() => new RectShape()))]);
            Element element = editor.Scene.Children.Single();
            var marker = new ElementMarker(MediaTime.FromSeconds(1), "intro", Colors.Orange, "fix later");
            var onWidth = new ElementMarker(MediaTime.FromSeconds(3), "width", Colors.Blue);
            onWidth.SetTarget(((RectShape)element.Objects.Single()).Width);
            element.Markers.AddRange([marker, onWidth]);
            var history = (HistoryManager)editor.GetService(typeof(HistoryManager))!;
            history.Commit("Add markers");
            ElementViewModel clip = timeline.GetViewModelFor(element)!;

            view = new TimelineTabView { DataContext = timeline };
            window = new Window { Content = view, Width = 1400, Height = 420 };
            window.Show();
            HeadlessTestHelpers.Render(5);
            ElementView elementView = view.GetVisualDescendants().OfType<ElementView>()
                .Single(v => ReferenceEquals(v.DataContext, clip));
            ElementMarkerStrip strip = elementView.FindControl<ElementMarkerStrip>("markerStrip")!;
            Rect pin = strip.GetPinBounds(marker)!.Value;
            // The marker's time counts from the clip's start.
            Assert.That(pin.Center.X, Is.EqualTo(MediaTime.FromSeconds(1).TimeToPixel(1)).Within(0.5));
            Assert.That(strip.GetPinBounds(onWidth)!.Value.Center.X, Is.EqualTo(MediaTime.FromSeconds(3).TimeToPixel(1)).Within(0.5));
            Point center = strip.TranslatePoint(pin.Center, window)!.Value;
            TimelineTestHost.WaitForHitTest(window, strip, center);
            // Beside the pins the clip keeps the pointer.
            Assert.That(window.InputHitTest(center + new Vector(40, 0)), Is.Not.SameAs(strip));
            // The tip of a pin on a property names the property.
            window.MouseMove(strip.TranslatePoint(strip.GetPinBounds(onWidth)!.Value.Center, window)!.Value);
            HeadlessTestHelpers.Render();
            Assert.That(ToolTip.GetTip(strip) as string, Does.StartWith("width").And.Contains(" · "));
            HeadlessCapture.SaveIfRequested(window, nameof(ElementMarkerViewTests), "clip-pins");

            window.MouseMove(center);
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            HeadlessTestHelpers.Render(3);
            Popup popup = window.OpenedPopups.Single(open => open.Child is DraggablePickerFlyoutPresenter);
            TextBox name = popup.Child!.GetVisualDescendants().OfType<TextBox>().First();
            Assert.That(name.Text, Is.EqualTo("intro"));
            int beforeEdit = history.UndoCount;
            name.Text = "renamed";
            // Something else, such as an agent, changes a value the editor leaves alone while it is open.
            marker.Note.Value = "changed elsewhere";
            Confirm(popup);
            Assert.Multiple(() =>
            {
                Assert.That(marker.Name.Value, Is.EqualTo("renamed"));
                Assert.That(marker.Note.Value, Is.EqualTo("changed elsewhere"), "closing writes only what was edited in it");
                Assert.That(history.UndoCount, Is.EqualTo(beforeEdit + 1), "the edit is one entry");
            });

            // A press beside the last one's spot, so it is not taken for a double click.
            Point press = center + new Vector(2, 0);
            Point drop = press + new Vector(MediaTime.FromSeconds(1).TimeToPixel(1), 0);
            int undoCount = history.UndoCount;
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(drop, RawInputModifiers.LeftMouseButton);
            window.MouseUp(drop, MouseButton.Left);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
                Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "the clip stays put");
                Assert.That(history.UndoCount, Is.EqualTo(undoCount + 1));
                Assert.That(window.OpenedPopups.Any(open => open.Child is DraggablePickerFlyoutPresenter), Is.False, "a drag opens no editor");
            });

            history.Undo();
            Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        }
        finally
        {
            foreach (Popup open in window?.OpenedPopups.ToArray() ?? []) open.Close();
            TimelineTestHost.Close(view, window);
        }
    }

    [AvaloniaTest]
    public async Task The_menu_of_an_element_pastes_where_it_was_opened()
    {
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
                "element-menu-paste", [new(MediaTime.Zero, MediaTime.FromSeconds(4), 0, new ElementSource.EngineObject(() => new RectShape()))]);
            view = new TimelineTabView { DataContext = timeline };
            window = new Window { Content = view, Width = 1400, Height = 420 };
            window.Show();
            HeadlessTestHelpers.Render(5);
            ClipboardHelper.OverrideClipboard = window.Clipboard;
            AppHelper.OverrideTopLevel = window;
            editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
            await timeline.GetViewModelFor(editor.Scene.Children.Single())!.Copy.ExecuteAsync();
            var element = view.GetVisualDescendants().OfType<ElementView>().Single();
            Point at = element.TranslatePoint(new Point(MediaTime.FromSeconds(2).TimeToPixel(1), element.Bounds.Height - 6), window)!.Value;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(ElementMarkerViewTests), "element-menu");
            FAMenuFlyoutItem paste = window.OpenedPopups.SelectMany(open => open.Child!.GetVisualDescendants().OfType<FAMenuFlyoutItem>())
                .Single(item => item.Text == Strings.Paste && item.IsEffectivelyVisible);

            HeadlessTestHelpers.Click(paste, move: true);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 2);

            Element pasted = editor.Scene.Children[1];
            Assert.Multiple(() =>
            {
                Assert.That(pasted.Start.Value.ToSeconds(), Is.EqualTo(2).Within(0.05), "The nearest free place is taken, as with any paste.");
                Assert.That(pasted.ZIndex.Value, Is.EqualTo(1));
                Assert.That(editor.Scene.Children[0].Length.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            });
        }
        finally
        {
            ClipboardHelper.OverrideClipboard = null;
            AppHelper.OverrideTopLevel = null;
            foreach (Popup open in window?.OpenedPopups.ToArray() ?? []) open.Close();
            TimelineTestHost.Close(view, window);
        }
    }

    // A marker has the same menu on the ruler and on an element, in place of the menu of what it is on.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_right_click_on_a_marker_edits_or_deletes_it(bool onElement)
    {
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
                "marker-menu", [new(MediaTime.Zero, MediaTime.FromSeconds(4), 0, new ElementSource.EngineObject(() => new RectShape()))]);
            Element element = editor.Scene.Children.Single();
            Marker marker = onElement ? new ElementMarker(MediaTime.FromSeconds(2), "intro") : new SceneMarker(MediaTime.FromSeconds(2), "intro");
            if (marker is ElementMarker ofElement) element.Markers.Add(ofElement);
            else editor.Scene.Markers.Add((SceneMarker)marker);
            editor.HistoryManager.Commit("Add a marker");
            view = new TimelineTabView { DataContext = timeline };
            window = new Window { Content = view, Width = 1400, Height = 420 };
            window.Show();
            HeadlessTestHelpers.Render(5);
            int steps = editor.HistoryManager.UndoCount;

            HeadlessTestHelpers.Click(Open(Strings.EditMenu), move: true);
            HeadlessTestHelpers.Render(4);
            Popup popup = window.OpenedPopups.Single(open => open.Child is DraggablePickerFlyoutPresenter);
            TextBox name = popup.Child!.GetVisualDescendants().OfType<TextBox>().First();
            Assert.That(name.Text, Is.EqualTo("intro"));
            popup.Close();
            HeadlessTestHelpers.Render(3);

            HeadlessTestHelpers.Click(Open(Strings.Delete), move: true);
            HeadlessTestHelpers.Render(3);
            Assert.That((element.Markers.Count, editor.Scene.Markers.Count), Is.EqualTo((0, 0)));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1));
            editor.HistoryManager.Undo();
            Assert.That(element.Markers.Count + editor.Scene.Markers.Count, Is.EqualTo(1));

            FAMenuFlyoutItem Open(string text)
            {
                Point point = PointOn();
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(window, nameof(ElementMarkerViewTests), $"marker-menu-{onElement}");
                FAMenuFlyoutItem[] items = [.. window.OpenedPopups.SelectMany(open => open.Child!.GetVisualDescendants().OfType<FAMenuFlyoutItem>())];
                Assert.That(items.Select(item => item.Text), Is.EqualTo(new[] { Strings.EditMenu, Strings.Delete }));
                return items.Single(item => item.Text == text);
            }

            Point PointOn()
            {
                if (marker is SceneMarker ofScene)
                {
                    var ruler = view.FindControl<Beutl.Editor.Components.Views.TimelineScale>("Scale")!;
                    double x = ofScene.Time.Value.TimeToPixel(ruler.Scale) - ruler.Offset.X;
                    double y = Enumerable.Range(0, (int)ruler.Bounds.Height).First(row => ruler.HitTestMarker(x, row) is not null);
                    return ruler.TranslatePoint(new Point(x, y + 1), window)!.Value;
                }

                ElementMarkerStrip strip = view.GetVisualDescendants().OfType<ElementMarkerStrip>().Single(item => item.Element == element);
                Point point = strip.TranslatePoint(strip.GetPinBounds((ElementMarker)marker)!.Value.Center, window)!.Value;
                TimelineTestHost.WaitForHitTest(window, strip, point);
                return point;
            }
        }
        finally
        {
            foreach (Popup open in window?.OpenedPopups.ToArray() ?? []) open.Close();
            TimelineTestHost.Close(view, window);
        }
    }

    [AvaloniaTest]
    public async Task Add_marker_in_the_clip_menu_marks_the_time_the_menu_was_opened_at()
    {
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, TimelineTabViewModel timeline) = await TimelineTestHost.OpenTimelineAsync(
                "clip-marker-menu", [new(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4), 0,
                    new ElementSource.EngineObject(() => new RectShape()))]);
            Element element = editor.Scene.Children.Single();
            var history = (HistoryManager)editor.GetService(typeof(HistoryManager))!;
            ElementViewModel clip = timeline.GetViewModelFor(element)!;

            view = new TimelineTabView { DataContext = timeline };
            window = new Window { Content = view, Width = 1400, Height = 420 };
            window.Show();
            HeadlessTestHelpers.Render(5);
            ElementView elementView = view.GetVisualDescendants().OfType<ElementView>()
                .Single(v => ReferenceEquals(v.DataContext, clip));
            Border border = elementView.FindControl<Border>("border")!;
            // 1.5 s into the clip, measured on the clip itself, which starts 1 s into the timeline.
            Point at = border.TranslatePoint(
                new Point(MediaTime.FromSeconds(1.5).TimeToPixel(1), border.Bounds.Height - 6), window)!.Value;
            TimelineTestHost.WaitForHitTest(window, border, at);
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            HeadlessTestHelpers.Render(3);

            var menu = (FAMenuFlyout)border.ContextFlyout!;
            Assert.That(window.GetVisualDescendants().OfType<FAMenuFlyoutPresenter>().Single().GetVisualDescendants().OfType<Border>()
                    .Select(part => (part.BorderBrush as Avalonia.Media.ISolidColorBrush)?.Color),
                Is.Not.Empty.And.None.EqualTo(clip.RestBorderColor.Value),
                "the menu does not take the outline of its element");
            FAMenuFlyoutItem add = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Name == "addMarker");
            Assert.That(add.IsEnabled, Is.True);
            add.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            menu.Hide();
            HeadlessTestHelpers.Render(3);

            ElementMarker marker = element.Markers.Single();
            Assert.Multiple(() =>
            {
                Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
                Assert.That(marker.TargetsProperty, Is.False);
                Assert.That(window.OpenedPopups.Any(open => open.Child is DraggablePickerFlyoutPresenter), Is.True,
                    "the new marker's editor opens");
            });

            foreach (Popup open in window.OpenedPopups.ToArray()) open.Close();
            HeadlessTestHelpers.Render(2);
            history.Undo();
            Assert.That(element.Markers, Is.Empty);
        }
        finally
        {
            foreach (Popup open in window?.OpenedPopups.ToArray() ?? []) open.Close();
            TimelineTestHost.Close(view, window);
        }
    }

    // Closes a marker's editor with its accept button, as a user does, which commits what was typed.
    internal static void Confirm(Popup popup)
    {
        popup.Child!.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AcceptButton")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(2);
        Assert.That(popup.IsOpen, Is.False);
    }
}
