using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;

namespace Beutl.HeadlessUITests;

// Markers on a property: the item of its menu that adds one, and the badge and tip of its button that show them.
[TestFixture, NonParallelizable]
public class PropertyMarkerMenuTests
{
    [AvaloniaTest]
    public async Task The_property_menu_marks_its_property_at_the_playhead_and_its_button_shows_the_marker()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("property-marker");
        var shape = new RectShape();
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.FromSeconds(1), MediaTime.FromSeconds(4));
        Element element = scene.Children.Single();
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
        var history = (HistoryManager)editor.GetService(typeof(HistoryManager))!;
        clock.Seek(MediaTime.FromSeconds(2.5));
        HeadlessTestHelpers.Settle();

        var adapter = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Width, shape);
        IPropertyEditorContext context = PropertyEditorResolver.CreateContext(
            adapter,
            [PropertyEditorExtension.Instance],
            PropertyEditorSurface.Panel
        )!;
        context.Accept(
            new PropertyEditorTestHost.ServiceVisitor(
                (typeof(Element), element),
                (typeof(Scene), scene),
                (typeof(IEditorClock), clock),
                (typeof(HistoryManager), history)
            )
        );
        Assert.That(
            PropertyEditorHost.TryCreateControl(context, PropertyEditorSurface.Panel, out Control? control),
            Is.True
        );
        control!.DataContext = context;
        control.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        var window = new Window
        {
            Content = control,
            Width = 420,
            Height = 420,
        };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(3);
            PropertyEditorMenu menuView = control.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();
            Button button = menuView.GetVisualDescendants().OfType<Button>().First();
            AvaloniaPath badge = menuView.FindControl<AvaloniaPath>("markerBadge")!;
            Assert.That(badge.IsVisible, Is.False);

            var menu = (FAMenuFlyout)button.ContextFlyout!;
            menu.ShowAt(button);
            HeadlessTestHelpers.Render(2);
            FAMenuFlyoutItem add = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Name == "addMarkerItem");
            Assert.That(add.IsVisible && add.IsEnabled, Is.True);
            add.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            menu.Hide();
            HeadlessTestHelpers.Render(3);

            ElementMarker marker = element.Markers.Single();
            Assert.Multiple(() =>
            {
                Assert.That(marker.IsOn(shape.Width), Is.True);
                // The playhead's time from the clip's start.
                Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            });

            Popup popup = window.OpenedPopups.Single(open => open.Child is FAPickerFlyoutPresenter);
            TextBox note = popup.Child!.GetVisualDescendants().OfType<TextBox>().Single(text => text.AcceptsReturn);
            int beforeNote = history.UndoCount;
            note.Text = "tuned on purpose";
            ElementMarkerViewTests.Confirm(popup);

            Assert.Multiple(() =>
            {
                Assert.That(marker.Note.Value, Is.EqualTo("tuned on purpose"));
                Assert.That(history.UndoCount, Is.EqualTo(beforeNote + 1), "the note is one entry");
                Assert.That(badge.IsVisible, Is.True);
                Assert.That(ToolTip.GetTip(menuView) as string, Does.Contain("tuned on purpose"));
            });

            menu.ShowAt(button);
            HeadlessTestHelpers.Render(2);
            Assert.That(
                menu.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text),
                Does.Contain(marker.Name.Value)
            );
            HeadlessCapture.SaveIfRequested(window, nameof(PropertyMarkerMenuTests), "property-menu");
            menu.Hide();
            HeadlessTestHelpers.Render(2);

            element.Markers.Remove(marker);
            HeadlessTestHelpers.Render(2);
            Assert.That(badge.IsVisible, Is.False);
        }
        finally
        {
            foreach (Popup open in window.OpenedPopups.ToArray())
                open.Close();
            window.Close();
            (context as IDisposable)?.Dispose();
        }
    }
}
