using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public class TimelineMarkerSearchTests
{
    [AvaloniaTest]
    public async Task Search_seeks_to_the_current_scene_time_only_for_a_live_result()
    {
        var (editor, timeline) = await TimelineTestHost.OpenTimelineAsync(
            "marker-search",
            [new(At(3), At(4), 0, new ElementSource.EngineObject(() => new RectShape()))]
        );
        var clip = editor.Scene.Children.Single();
        var marker = new ElementMarker(At(2), "Title", note: "入場");
        clip.Markers.Add(marker);
        editor.Scene.Markers.Add(new SceneMarker(At(1), "Intro"));
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 1400,
            Height = 420,
        };
        try
        {
            window.Show();
            clock.Seek(At(0));
            HeadlessTestHelpers.Render(5);

            var (box, list) = OpenSearch();
            Assert.That(box.IsFocused, Is.True);
            box.Text = "not found";
            HeadlessTestHelpers.Settle();
            Assert.That(list.ItemCount, Is.Zero);
            SendKey(box, Key.Enter, PhysicalKey.Enter);
            Assert.That(timeline.CurrentTime.Value, Is.EqualTo(At(0)));
            SendKey(box, Key.Escape, PhysicalKey.Escape);
            Assert.That(timeline.CurrentTime.Value, Is.EqualTo(At(0)));

            (box, list) = OpenSearch();
            box.Text = "入場";
            HeadlessTestHelpers.Settle();
            Assert.That(list.ItemCount, Is.EqualTo(1));
            SendKey(box, Key.Enter, PhysicalKey.Enter);
            Assert.That(timeline.CurrentTime.Value, Is.EqualTo(At(5)));

            marker.Note.Value = "revised";
            (box, list) = OpenSearch();
            box.Text = "revised";
            HeadlessTestHelpers.Settle();
            Assert.That(list.ItemCount, Is.EqualTo(1));
            clip.Markers.Remove(marker);
            clock.Seek(At(0));
            SendKey(box, Key.Enter, PhysicalKey.Enter);
            Assert.That(list.ItemCount, Is.Zero);
            Assert.That(timeline.CurrentTime.Value, Is.EqualTo(At(0)));

            (TextBox Box, ListBox List) OpenSearch()
            {
                var button = view.FindControl<Button>("SearchMarkersButton")!;
                var point = HeadlessTestHelpers.Center(button, window);
                TimelineTestHost.WaitForHitTest(window, button, point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                HeadlessTestHelpers.Render(5);
                var popup = window.OpenedPopups.Single(pop =>
                    pop.Child?.GetVisualDescendants().OfType<TextBox>().Any(b => b.Name == "MarkerSearchBox") == true
                );
                var descendants = popup.Child!.GetVisualDescendants().ToArray();
                return (
                    descendants.OfType<TextBox>().Single(b => b.Name == "MarkerSearchBox"),
                    descendants.OfType<ListBox>().Single(b => b.Name == "MarkerSearchResults")
                );
            }
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }
    }

    private static void SendKey(Control target, Key key, PhysicalKey physicalKey)
    {
        TopLevel.GetTopLevel(target)!.KeyPress(key, RawInputModifiers.None, physicalKey, null);
        HeadlessTestHelpers.Settle();
    }

    private static MediaTime At(int seconds) => MediaTime.FromSeconds(seconds);
}
