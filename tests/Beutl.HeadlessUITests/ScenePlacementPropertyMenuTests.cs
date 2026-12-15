using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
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
}
