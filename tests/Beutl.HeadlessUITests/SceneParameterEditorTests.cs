using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.AgentToolkit.Sessions;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class SceneParameterEditorTests
{
    [AvaloniaTest]
    public async Task Connect_two_sources_edit_the_default_and_override_only_one_placement()
    {
        var (project, source, sourceEditor) = await TestShell.OpenNewSceneAsync("scene-parameters");
        var first = new RectShape();
        var second = new RectShape();
        Element firstClip = AddClip(source, first);
        firstClip.Name.Value = "Headline plate";
        Element secondClip = AddClip(source, second);
        secondClip.Name.Value = "Shadow plate";
        Assert.That(source.TryCreateParameter(first.Id.Value, first.Width.Name, "Card width", out SceneParameter? parameter), Is.True);
        Assert.That(parameter, Is.Not.Null);
        sourceEditor.HistoryManager.Commit("Fixture");

        using var tab = new ElementPropertyTabViewModel(sourceEditor);
        tab.Element.Value = secondClip;
        HeadlessTestHelpers.Settle();
        var property = PropertyEditorTestHost.FindNumberEditor(tab.Items.Single().Properties, second.Width);
        var menu = new PropertyEditorMenu { DataContext = property };
        var window = new Window { Width = 520, Height = 700, Content = menu };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Button button = menu.GetVisualDescendants().OfType<Button>().First();
            HeadlessTestHelpers.Click(button, ticks: 0);
            var flyout = (FAMenuFlyout)button.ContextFlyout!;
            FAMenuFlyoutSubItem parameters = flyout.Items.OfType<FAMenuFlyoutSubItem>().Single(item => Equals(item.Text, Strings.SceneParams_Title));
            FAMenuFlyoutSubItem connect = parameters.Items.OfType<FAMenuFlyoutSubItem>().Single(item => Equals(item.Text, Strings.SceneParams_Connect));
            FAMenuFlyoutItem target = connect.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Text, "Card width"));

            if (HeadlessCapture.IsRequested)
            {
                await OpenSubmenuAsync(parameters, connect);
                await OpenSubmenuAsync(connect, target);
                HeadlessCapture.SaveIfRequested(target, nameof(SceneParameterEditorTests), "connect-property");
            }
            target.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            flyout.Hide();
            Assert.That(parameter!.Targets, Has.Count.EqualTo(2));

            using var settingsModel = new SceneSettingsTabViewModel(sourceEditor);
            var settings = new SceneSettingsTabView { DataContext = settingsModel };
            window.Content = settings;
            HeadlessTestHelpers.Render(3);
            var sourcePanel = settings.GetVisualDescendants().OfType<SceneParametersPanel>().Single();
            NumberEditor<float> defaultEditor = sourcePanel.GetVisualDescendants().OfType<NumberEditor<float>>().Single();
            Change(defaultEditor, 100, 120);
            HeadlessTestHelpers.Settle();
            Assert.That(parameter.GetDefaultJson(), Is.EqualTo("120"));
            HeadlessCapture.SaveIfRequested(settings, nameof(SceneParameterEditorTests), "source-defaults");
            Assert.That(sourcePanel.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Any(item =>
                item.Text?.StartsWith(firstClip.Name.Value, StringComparison.Ordinal) == true
                || item.Text?.StartsWith(secondClip.Name.Value, StringComparison.Ordinal) == true), Is.False);

            var selection = sourceEditor.GetRequiredService<IEditorSelection>();
            foreach (Element clipToReveal in new[] { firstClip, secondClip })
            {
                var (sourceMenu, _) = OpenPropertyMenu(sourcePanel);
                Assert.That(sourceMenu.Items.OfType<FAMenuFlyoutSubItem>().Any(item => Equals(item.Text, Strings.SceneParams_Title)), Is.False);
                Assert.That(sourceMenu.Items.OfType<FAMenuFlyoutSubItem>()
                    .Single(item => Equals(item.Text, Strings.SceneParams_Disconnect)).Items, Has.Count.EqualTo(2));
                var navigation = sourceMenu.Items.OfType<FAMenuFlyoutSubItem>()
                    .Single(item => Equals(item.Text, Strings.SceneParams_GoToConnection));
                var entry = navigation.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => ((string)item.Text!).StartsWith(clipToReveal.Name.Value, StringComparison.Ordinal));
                await OpenSubmenuAsync(navigation, entry);
                if (ReferenceEquals(clipToReveal, firstClip))
                    HeadlessCapture.SaveIfRequested(entry, nameof(SceneParameterEditorTests), "source-navigation");
                HeadlessTestHelpers.Click(entry);
                sourceMenu.Hide();
                await HeadlessTestHelpers.WaitUntilAsync(() => selection.SelectedObject.Value == clipToReveal);
                Assert.That(sourceEditor.FindToolTab<ElementPropertyTabViewModel>(item => item.Element.Value == clipToReveal), Is.Not.Null);
            }
            Assert.That(parameter.Targets, Has.Count.EqualTo(2), "Navigation must not change connections.");

            Scene destination = ProjectOperations.AddScene(project, new SceneCreateOptions(
                640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(5), "Placement scene"));
            var edited = new SceneDrawable { ReferencedScene = { Value = source } };
            var untouched = new SceneDrawable { ReferencedScene = { Value = source } };
            Element editedClip = AddClip(destination, edited);
            editedClip.Start.Value = MediaTime.FromSeconds(1);
            Element untouchedClip = AddClip(destination, untouched);
            TestShell.Editor.ActivateTabItem(destination);
            HeadlessTestHelpers.Settle();
            var destinationEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value!;
            using var placementTab = new ElementPropertyTabViewModel(destinationEditor);
            placementTab.Element.Value = editedClip;
            HeadlessTestHelpers.Settle();
            EngineObjectPropertyViewModel placementEditor = placementTab.Items.Single();
            Assert.That(placementEditor.FindPropertyEditor(edited, nameof(SceneDrawable.ParameterOverrides)), Is.Null,
                "Raw storage must not be editable through an additional generic property row.");
            var view = new EngineObjectPropertyView { DataContext = placementEditor };
            window.Content = view;
            HeadlessTestHelpers.Render(3);
            var placementPanel = view.GetVisualDescendants().OfType<SceneParametersPanel>().Single();
            NumberEditor<float> inline = placementPanel.GetVisualDescendants().OfType<NumberEditor<float>>().Single();
            var expander = placementPanel.FindControl<ToggleButton>("expandToggle")!;
            var chevron = expander.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
                .Single(item => item.Name == "PART_ExpandCollapseChevron");
            var heading = (Avalonia.Controls.TextBlock)expander.Content!;
            Assert.That(chevron.TranslatePoint(default, expander)!.Value.X, Is.GreaterThan(expander.Bounds.Width / 2));
            Assert.That(heading.TranslatePoint(default, expander)!.Value.X, Is.LessThan(expander.Bounds.Width / 2));
            var nestedContent = placementPanel.FindControl<Panel>("content")!;
            var treeLine = nestedContent.GetVisualDescendants().OfType<TreeLineDecorator>().Single();
            Assert.That(expander.IsChecked, Is.True);
            Assert.That(treeLine.IsEffectivelyVisible, Is.True);
            HeadlessTestHelpers.Click(chevron);
            await HeadlessTestHelpers.WaitUntilAsync(() => !inline.IsEffectivelyVisible);
            Assert.That(treeLine.IsEffectivelyVisible, Is.False);
            if (HeadlessCapture.IsRequested)
            {
                // The content closes before the standard chevron rotation finishes.
                await Task.Delay(200);
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(view, nameof(SceneParameterEditorTests), "placement-collapsed");
            }
            HeadlessTestHelpers.Click(chevron);
            await HeadlessTestHelpers.WaitUntilAsync(() => inline.IsEffectivelyVisible);
            Assert.That(treeLine.IsEffectivelyVisible, Is.True);
            Assert.That(treeLine.Bounds.X, Is.LessThan(inline.TranslatePoint(default, nestedContent)!.Value.X));

            int beforeEdit = destinationEditor.HistoryManager.UndoCount;
            Assert.Multiple(() =>
            {
                Assert.That(inline.Value, Is.EqualTo(120));
                Assert.That(edited.FindParameterOverride(parameter.Id.Value), Is.Null, "Inspecting the placement does not author an override.");
                Assert.That(placementPanel.GetVisualDescendants().Any(item => (item as Button)?.Name == "OpenParameterSource"), Is.False);
            });
            Change(inline, 120, 240);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(edited.GetEffectiveParameterJson(parameter), Is.EqualTo("240"));
                Assert.That(untouched.GetEffectiveParameterJson(parameter), Is.EqualTo("120"));
                Assert.That(parameter.GetDefaultJson(), Is.EqualTo("120"));
                Assert.That(first.Width.Value, Is.EqualTo(100));
                Assert.That(second.Width.Value, Is.EqualTo(100));
                Assert.That(destinationEditor.HistoryManager.UndoCount, Is.EqualTo(beforeEdit + 1));
            });
            HeadlessCapture.SaveIfRequested(view, nameof(SceneParameterEditorTests), "placement-override");

            // A rename from the source scene reaches an already open placement inspector,
            // including when the source history replays the old name.
            parameter.Name.Value = "External rename";
            sourceEditor.HistoryManager.Commit("Rename from source");
            HeadlessTestHelpers.Settle();
            Assert.That(placementPanel.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Select(item => item.Text),
                Does.Contain("External rename"));
            Assert.That(sourceEditor.HistoryManager.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.That(placementPanel.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Select(item => item.Text),
                Does.Contain("Card width"));
            inline = placementPanel.GetVisualDescendants().OfType<NumberEditor<float>>().Single();

            var (placementMenu, placementMenuButton) = OpenPropertyMenu(placementPanel);
            FAMenuFlyoutItem reset = placementMenu.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Text, Strings.Reset));
            Assert.That(reset.IsEffectivelyEnabled, Is.True, "The popup action must be enabled for an editable placement.");
            HeadlessTestHelpers.Click(reset);
            placementMenu.Hide();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(edited.FindParameterOverride(parameter.Id.Value), Is.Null);
                Assert.That(edited.GetEffectiveParameterJson(parameter), Is.EqualTo("120"));
                Assert.That(inline.Value, Is.EqualTo(120));
            });

            (placementMenu, placementMenuButton) = OpenPropertyMenu(placementPanel);
            FAMenuFlyoutItem animate = placementMenu.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Text, Strings.EditAnimation));
            Assert.That(animate.IsVisible, Is.True);
            HeadlessCapture.SaveIfRequested(animate, nameof(SceneParameterEditorTests), "placement-property-menu");
            animate.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            placementMenu.Hide();
            HeadlessTestHelpers.Render(3);
            var animation = edited.FindParameterInputProperty(parameter)?.GetKeyFrameAnimation() as KeyFrameAnimation<float>;
            Assert.That(animation?.KeyFrames, Has.Count.EqualTo(1));
            var graph = destinationEditor.FindToolTab<GraphEditorTabViewModel>()!;
            var graphSelection = graph.SelectedTreeItem.Value;
            Assert.That(graphSelection?.Animation, Is.SameAs(animation));
            Assert.That(graphSelection?.Name.Value, Is.EqualTo("Card width"));

            placementMenuButton = placementPanel.GetVisualDescendants().OfType<PropertyEditorMenu>().Single()
                .GetVisualDescendants().OfType<Button>().First();
            inline = placementPanel.GetVisualDescendants().OfType<NumberEditor<float>>().Single();
            var clock = destinationEditor.GetRequiredService<IEditorClock>();
            clock.Seek(MediaTime.FromSeconds(1.5));
            HeadlessTestHelpers.Render(3);
            HeadlessTestHelpers.Click(placementMenuButton);
            HeadlessTestHelpers.Render(3);
            Assert.That(animation!.KeyFrames, Has.Count.EqualTo(2));
            Change(inline, 120, 200);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(((KeyFrame<float>)animation.KeyFrames[0]).Value.Value, Is.EqualTo(120));
                Assert.That(animation.KeyFrames[1].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
                Assert.That(((KeyFrame<float>)animation.KeyFrames[1]).Value.Value, Is.EqualTo(200));
                Assert.That(untouched.FindParameterInputProperty(parameter), Is.Null);
            });
            HeadlessCapture.SaveIfRequested(view, nameof(SceneParameterEditorTests), "animated-placement");

            var timeline = destinationEditor.FindToolTab<TimelineTabViewModel>()!;
            ElementViewModel clip = timeline.GetViewModelFor(editedClip)!;
            clip.SetTimelineViewAttached(true);
            Assert.That(clip.KeyFrameMarkTimes.Value, Is.Not.Empty);

            (placementMenu, _) = OpenPropertyMenu(placementPanel);
            var editInline = placementMenu.Items.OfType<FAMenuFlyoutItem>()
                .Single(item => Equals(item.Text, Strings.EditAnimationInInlineView));
            editInline.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            placementMenu.Hide();

            var otherAnimation = new KeyFrameAnimation<float>();
            otherAnimation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 120 } });
            untouched.GetParameterInputProperty(parameter)!.SetPropertyAnimation(otherAnimation);
            timeline.AttachInline(ElementAnimations.ReadMenu(untouchedClip).Single().Adapter, untouchedClip);
            Assert.That(timeline.Inlines, Has.Count.EqualTo(2));

            // A document edit can replace the animation without changing the holder or closing the layer.
            var replacementAnimation = new KeyFrameAnimation<float>();
            replacementAnimation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 180 } });
            untouched.FindParameterInputProperty(parameter)!.SetPropertyAnimation(replacementAnimation);
            HeadlessTestHelpers.Settle();
            Assert.That(timeline.Inlines.Single(item => item.Element.Model == untouchedClip).Property.Animation,
                Is.SameAs(replacementAnimation));

            Guid parameterId = parameter.Id.Value;
            window.Content = settings;
            HeadlessTestHelpers.Render(3);
            var (optionsFlyout, _) = OpenPropertyMenu(settings.GetVisualDescendants().OfType<SceneParametersPanel>().Single());
            FAMenuFlyoutItem rename = optionsFlyout.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Text, Strings.RenameMenu));
            rename.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            optionsFlyout.Hide();
            await HeadlessTestHelpers.WaitUntilAsync(() => window.GetVisualDescendants().OfType<FAContentDialog>().Any());
            var dialog = window.GetVisualDescendants().OfType<FAContentDialog>().Single();
            ((TextBox)dialog.Content!).Text = "Headline width";
            HeadlessTestHelpers.Render(3);
            HeadlessTestHelpers.Click(dialog.GetVisualDescendants().OfType<Button>().Single(item => Equals(item.Content, Strings.Save)));
            await HeadlessTestHelpers.WaitUntilAsync(() => parameter.Name.Value == "Headline width");
            HeadlessTestHelpers.Settle();
            Assert.That(graph.SelectedTreeItem.Value?.Name.Value, Is.EqualTo("Headline width"));
            Assert.That(parameter.Id.Value, Is.EqualTo(parameterId));
            Assert.That(edited.FindParameterInputProperty(parameter)?.GetKeyFrameAnimation(), Is.SameAs(animation));

            HeadlessTestHelpers.Render(3);
            (optionsFlyout, _) = OpenPropertyMenu(settings.GetVisualDescendants().OfType<SceneParametersPanel>().Single());
            FAMenuFlyoutItem delete = optionsFlyout.Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Text, Strings.Remove));
            delete.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            optionsFlyout.Hide();
            Assert.That(source.Parameters, Is.Empty);
            Assert.That(edited.GetEffectiveParameterJson(parameter), Is.Null);
            HeadlessTestHelpers.Settle();
            Assert.That(clip.KeyFrameMarkTimes.Value, Is.Empty, "Deleting the source parameter removes the placement’s timeline marks.");
            Assert.That(timeline.Inlines, Is.Empty, "Both inline entry points close a deleted track after the inspector is detached.");
            Assert.That(graph.Items, Is.Empty);
            Assert.That(graph.SelectedAnimation.Value, Is.Null);
            Assert.That(sourceEditor.HistoryManager.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.That(graph.Items.Single().Object, Is.SameAs(animation));
            Assert.That(untouched.FindParameterInputProperty(parameter)?.GetKeyFrameAnimation(), Is.SameAs(replacementAnimation));
            Assert.That(clip.KeyFrameMarkTimes.Value, Is.Not.Empty, "Undo restores the original track marks.");
            Assert.That(source.Parameters.Single().Id.Value, Is.EqualTo(parameterId));
            Assert.That(edited.FindParameterInputProperty(source.Parameters.Single())?.GetKeyFrameAnimation(), Is.SameAs(animation));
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

    private static (FAMenuFlyout Flyout, Button Button) OpenPropertyMenu(SceneParametersPanel panel)
    {
        var menu = panel.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();
        Assert.That(menu.DataContext, Is.InstanceOf<PropertyEditorViewModel>());
        var button = menu.GetVisualDescendants().OfType<Button>().First();
        var flyout = (FAMenuFlyout)button.ContextFlyout!;
        flyout.ShowAt(button);
        HeadlessTestHelpers.Render(3);
        return (flyout, button);
    }

    private static void Change(NumberEditor<float> control, float before, float after)
    {
        control.Value = after;
        control.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(after, before, PropertyEditor.ValueChangedEvent));
        control.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(after, before, PropertyEditor.ValueConfirmedEvent));
    }

    private static Element AddClip(Scene scene, Beutl.Engine.EngineObject obj)
    {
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.Uri = new Uri(scene.Uri!, $"{element.Id.Value:N}.belm");
        element.AddObject(obj);
        scene.Children.Add(element);
        return element;
    }
}
