using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class ScenePlacementPropertyMenuTests
{
    [AvaloniaTest]
    public async Task Placement_inspector_edits_and_resets_without_opening_a_menu()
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
            "The raw override list must not bypass the parameter controls.");
        var view = new EngineObjectPropertyView { DataContext = objectEditor };
        var window = new Window { Width = 440, Height = 340, Content = view };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            StackPanel rows = view.FindControl<StackPanel>("sceneParameterRows")!;
            Grid row = (Grid)rows.Children.Single();
            string[] shown = row.GetVisualDescendants().OfType<TextBlock>().Select(label => label.Text!).ToArray();
            Assert.That(shown, Does.Contain("Card width").And.Contain("250").And.Contain(Strings.SceneProps_Overridden));
            Button reset = row.Children.OfType<Button>().Single(button => Equals(button.Content, Strings.Reset));
            Button edit = row.Children.OfType<Button>().Single(button => Equals(button.Content, Strings.Edit));
            HeadlessCapture.SaveIfRequested(view, nameof(ScenePlacementPropertyMenuTests), "placement-override");

            HeadlessTestHelpers.Click(edit, ticks: 0);
            await HeadlessTestHelpers.WaitUntilAsync(() => window.GetVisualDescendants().OfType<FAContentDialog>().Any());
            FAContentDialog dialog = window.GetVisualDescendants().OfType<FAContentDialog>().Single();
            var input = dialog.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.That(input.Text, Is.EqualTo("250"));
            input.Text = "320";
            Button apply = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PrimaryButton");
            HeadlessTestHelpers.Click(apply, ticks: 0);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                rows.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "320")
                && !window.GetVisualDescendants().OfType<FAContentDialog>().Any());

            reset = ((Grid)rows.Children.Single()).Children.OfType<Button>().Single(button => Equals(button.Content, Strings.Reset));
            int undoCount = editor.HistoryManager.UndoCount;
            Assert.That(reset.IsEnabled, Is.True);
            HeadlessTestHelpers.Click(reset, ticks: 0);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                rows.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == Strings.SceneProps_Inherited));
            Assert.That(rows.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "100"), Is.True);
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(view, nameof(ScenePlacementPropertyMenuTests), "placement-inherited");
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
    public async Task Property_menu_can_publish_directly_and_remove_with_history()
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

            flyout.Hide();
            HeadlessTestHelpers.Settle();
            flyout.ShowAt(button);
            HeadlessTestHelpers.Settle();
            var expose = (FAMenuFlyoutItem)flyout.Items[0]!;
            Assert.That(expose.Text, Is.EqualTo(Strings.SceneProps_Expose),
                "An eligible property must offer publishing directly, not in a submenu.");
            HeadlessCapture.SaveIfRequested(expose, nameof(ScenePlacementPropertyMenuTests), "source-expose-direct");
            HeadlessTestHelpers.Click(expose, ticks: 0);
            await HeadlessTestHelpers.WaitUntilAsync(() => window.GetVisualDescendants().OfType<FAContentDialog>().Any());
            FAContentDialog dialog = window.GetVisualDescendants().OfType<FAContentDialog>().Single();
            dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "Card width";
            Button save = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PrimaryButton");
            HeadlessTestHelpers.Click(save, ticks: 0);
            await HeadlessTestHelpers.WaitUntilAsync(() => scene.ExposedProperties.Count == 1);
            Assert.That(scene.ExposedProperties.Single().DisplayName.Value, Is.EqualTo("Card width"));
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
