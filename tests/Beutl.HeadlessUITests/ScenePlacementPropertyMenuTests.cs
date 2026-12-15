using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class ScenePlacementPropertyMenuTests
{
    [AvaloniaTest]
    public async Task Placement_menu_lists_overrides_and_reset_only_changes_the_placement()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("scene-override-menu");
        var template = new Scene(320, 180, "Template");
        var shape = new RectShape { Width = { Value = 100 } };
        var source = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        source.AddObject(shape);
        template.Children.Add(source);

        var exposure = new SceneExposedProperty
        {
            ElementId = { Value = source.Id.Value },
            ObjectId = { Value = shape.Id.Value },
            PropertyName = { Value = shape.Width.Name },
            DisplayName = { Value = "Card width" }
        };
        template.ExposedProperties.Add(exposure);
        var placement = new SceneDrawable { ReferencedScene = { Value = template } };
        var clip = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        clip.Uri = new Uri(scene.Uri!, "placement.belm");
        clip.AddObject(placement);
        scene.Children.Add(clip);
        Assert.That(placement.TrySetPropertyOverride(exposure.Id.Value, "250"), Is.True);
        editor.HistoryManager.Commit("Fixture");

        using var tab = new ElementPropertyTabViewModel(editor);
        tab.Element.Value = clip;
        HeadlessTestHelpers.Settle();
        EngineObjectPropertyViewModel objectEditor = tab.Items.Single();
        Assert.That(objectEditor.Properties.OfType<PropertyEditorViewModel>().Select(item => item.PropertyAdapter)
            .Any(adapter => ReferenceEquals(adapter.GetEngineProperty(), placement.PropertyOverrides)), Is.False,
            "The raw override list must not bypass the typed parameter menu.");
        var view = new EngineObjectPropertyView { DataContext = objectEditor };
        var window = new Window { Width = 420, Height = 300, Content = view };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Grid header = view.FindControl<Grid>("headerPanel")!;
            var menu = (FAMenuFlyout)header.ContextFlyout!;
            menu.ShowAt(header);
            HeadlessTestHelpers.Settle();
            var category = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => Equals(item.Text, Strings.SceneProps_Overrides));
            var entry = category.Items.OfType<FAMenuFlyoutSubItem>().Single(item => Equals(item.Text, "Card width"));
            FAMenuFlyoutItem reset = entry.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Text, Strings.Reset));

            if (HeadlessCapture.IsRequested)
            {
                await OpenSubmenuAsync(category, entry);
                HeadlessCapture.SaveIfRequested(entry, nameof(ScenePlacementPropertyMenuTests), "placement-parameters");
                await OpenSubmenuAsync(entry, reset);
                HeadlessCapture.SaveIfRequested(reset, nameof(ScenePlacementPropertyMenuTests), "placement-override");
            }

            int undoCount = editor.HistoryManager.UndoCount;
            Assert.That(reset.IsEnabled, Is.True);
            reset.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            Assert.Multiple(() =>
            {
                Assert.That(placement.PropertyOverrides, Is.Empty);
                Assert.That(shape.Width.Value, Is.EqualTo(100));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Property_menu_can_remove_an_exposure_and_records_history()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("scene-property-menu");
        var shape = new RectShape();
        var clip = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        clip.Uri = new Uri(scene.Uri!, "clip.belm");
        clip.AddObject(shape);
        scene.Children.Add(clip);
        var exposure = new SceneExposedProperty
        {
            ElementId = { Value = clip.Id.Value },
            ObjectId = { Value = shape.Id.Value },
            PropertyName = { Value = shape.Width.Name },
            DisplayName = { Value = "Card width" }
        };
        scene.ExposedProperties.Add(exposure);

        using var tab = new ElementPropertyTabViewModel(editor);
        tab.Element.Value = clip;
        HeadlessTestHelpers.Settle();
        var property = PropertyEditorTestHost.FindNumberEditor(tab.Items.Single().Properties, shape.Width);
        var menu = new PropertyEditorMenu { DataContext = property };
        var window = new Window { Width = 360, Height = 300, Content = menu };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Button button = menu.GetVisualDescendants().OfType<Button>().First();
            HeadlessTestHelpers.Click(button, ticks: 0);
            var flyout = (FAMenuFlyout)button.ContextFlyout!;
            FAMenuFlyoutSubItem exposureMenu = flyout.Items.OfType<FAMenuFlyoutSubItem>()
                .Single(item => Equals(item.Text, Strings.SceneProps_Exposure));
            FAMenuFlyoutItem remove = exposureMenu.Items.OfType<FAMenuFlyoutItem>()
                .Single(item => Equals(item.Text, Strings.Remove));

            if (HeadlessCapture.IsRequested)
            {
                HeadlessCapture.SaveIfRequested(exposureMenu, nameof(ScenePlacementPropertyMenuTests), "source-property-menu");
                await OpenSubmenuAsync(exposureMenu, remove);
                HeadlessCapture.SaveIfRequested(remove, nameof(ScenePlacementPropertyMenuTests), "source-exposure");
            }

            editor.HistoryManager.Commit("Fixture");
            int prior = editor.HistoryManager.UndoCount;
            remove.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            Assert.Multiple(() =>
            {
                Assert.That(scene.ExposedProperties, Is.Empty);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(prior + 1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task OpenSubmenuAsync(FAMenuFlyoutSubItem submenu, Visual child)
    {
        Assert.That(submenu.Focus(), Is.True);
        TopLevel root = TopLevel.GetTopLevel(submenu)!;
        root.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        root.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        await HeadlessTestHelpers.WaitUntilAsync(() => TopLevel.GetTopLevel(child) is not null);
        HeadlessTestHelpers.Render(3);
    }
}
