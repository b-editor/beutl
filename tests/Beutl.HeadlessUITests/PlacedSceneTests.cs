using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor.Components;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// A scene that is on the timeline of another one: the ways to it, and the ways that put it there.
[TestFixture, NonParallelizable]
public sealed class PlacedSceneTests
{
    private static Scene? OpenScene => (TestShell.Editor.SelectedTabItem.Value?.Context.Value as EditViewModel)?.Scene;

    [AvaloniaTest]
    public async Task A_double_click_in_the_preview_opens_the_scene_at_the_moment_that_is_shown()
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(static () => PreviewEditingHost.Rect(100, 100, x: 500));
        (Scene placed, _) = await PlaceAsync(host.Editor);
        Seek(host.Editor, 3);
        await host.RenderAsync();

        // The press reaches the scene by what it shows in the middle of the frame.
        HeadlessTestHelpers.DoubleClick(host.Window, host.ToWindow(PreviewEditingHost.Middle));
        await HeadlessTestHelpers.WaitUntilAsync(() => OpenScene == placed);

        // From 1 s on, with the first second and a half left out.
        Assert.That(CurrentTime(placed), Is.EqualTo(MediaTime.FromSeconds(3.5)));
    }

    [AvaloniaTest]
    public async Task The_menu_of_the_preview_opens_the_scene_of_a_placement_only()
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(static () => PreviewEditingHost.Rect(100, 100, x: 500));
        (Scene placed, _) = await PlaceAsync(host.Editor);
        Seek(host.Editor, 3);
        await host.RenderAsync();
        FAMenuFlyoutItem open = host.Menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.OpenScene);

        await host.PressAsync(new Point(PreviewEditingHost.Middle.X + 500, PreviewEditingHost.Middle.Y), button: MouseButton.Right);
        Assert.That(open.IsVisible, Is.False, "a shape");
        host.Menu.Hide();

        await host.PressAsync(PreviewEditingHost.Middle, button: MouseButton.Right);
        Assert.That(open.IsVisible, Is.True, "a scene");
        open.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        await HeadlessTestHelpers.WaitUntilAsync(() => OpenScene == placed);
    }

    [AvaloniaTest]
    public async Task The_menu_on_the_timeline_opens_the_scene_and_leaves_its_playhead_while_this_one_is_beside_the_element()
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync();
        (Scene placed, Element element) = await PlaceAsync(host.Editor);
        Seek(host.Editor, 0);
        await host.RenderAsync();
        ElementView view = host.Window.GetVisualDescendants().OfType<ElementView>()
            .Single(view => (view.DataContext as ElementViewModel)?.Model == element);
        Border border = view.GetVisualDescendants().OfType<Border>().First(border => border.ContextFlyout is FAMenuFlyout);
        var menu = (FAMenuFlyout)border.ContextFlyout!;

        menu.ShowAt(border);
        HeadlessTestHelpers.Render(3);
        FAMenuFlyoutItem open = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item is { IsVisible: true } && item.Text == Strings.OpenScene);
        open.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        await HeadlessTestHelpers.WaitUntilAsync(() => OpenScene == placed);

        Assert.That(CurrentTime(placed), Is.EqualTo(MediaTime.Zero));
    }

    [AvaloniaTest]
    public async Task A_sound_leads_to_the_moment_that_it_plays()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("placed-scene-sound");
        Scene placed = AddScene(editor, "Placed");
        var sound = new SceneSound
        {
            ReferencedScene = { Expression = new ReferenceExpression<Scene?>(placed.Id.Value) },
            OffsetPosition = { Value = MediaTime.FromSeconds(1) },
            Speed = { Value = 200 },
        };
        await TestShell.AddElementAsync(editor, () => sound, MediaTime.FromSeconds(1), MediaTime.FromSeconds(4), 0);

        Assert.Multiple(() =>
        {
            Assert.That(PlacedScene.Find(sound), Is.SameAs(placed));
            Assert.That(PlacedScene.FindTime(sound, placed, MediaTime.FromSeconds(2)), Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(PlacedScene.FindTime(sound, placed, MediaTime.FromSeconds(6)), Is.Null);
        });

        // An effect plays it at half the speed, until nobody can tell how fast it is (#6851).
        var stretch = new TimeStretchEffect { Speed = { Value = 50 } };
        sound.Effect.Value = stretch;
        Assert.That(PlacedScene.FindTime(sound, placed, MediaTime.FromSeconds(2)), Is.EqualTo(MediaTime.FromSeconds(2)));
        stretch.Speed.Expression = new StringExpression<float>("50f");
        Assert.That(PlacedScene.FindTime(sound, placed, MediaTime.FromSeconds(2)), Is.Null);
    }

    [AvaloniaTest]
    public async Task There_is_no_way_to_the_scene_itself_or_to_one_that_is_gone()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("placed-scene-none");
        var itself = new SceneDrawable { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(scene.Id.Value) } };
        var gone = new SceneDrawable { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(Guid.NewGuid()) } };
        await TestShell.AddElementAsync(editor, () => itself, MediaTime.Zero, MediaTime.FromSeconds(1), 0);
        await TestShell.AddElementAsync(editor, () => gone, MediaTime.Zero, MediaTime.FromSeconds(1), 1);

        Assert.That(new[] { itself, gone, null }.Select(PlacedScene.Find), Is.All.Null);
    }

    [AvaloniaTest]
    public async Task A_scene_is_dropped_on_the_timeline_from_the_file_tab_or_as_a_file([Values] bool asFile)
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync();
        Scene placed = AddScene(host.Editor, "Placed", 2560, 1440);
        AddElement(placed, new SourceSound());
        int undoCount = host.History.UndoCount;
        await DropAsync(host, placed.Uri!.LocalPath, asFile);
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Editor.Scene.Children.Count == 2);

        Element picture = host.Editor.Scene.Children.Single(element => element.Objects.OfType<SceneDrawable>().Any());
        Element sound = host.Editor.Scene.Children.Single(element => element.Objects.OfType<SceneSound>().Any());
        Assert.Multiple(() =>
        {
            Assert.That(PlacedScene.Find(picture.Objects.Single()), Is.SameAs(placed));
            Assert.That(PlacedScene.Find(sound.Objects.Single()), Is.SameAs(placed));
            Assert.That(new[] { picture, sound }.Select(element => element.Name.Value), Is.All.EqualTo("Placed"));
            Assert.That(new[] { picture, sound }.Select(element => element.Length.Value), Is.All.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(sound.Start.Value, Is.EqualTo(picture.Start.Value));
            Assert.That((picture.ZIndex.Value, sound.ZIndex.Value), Is.EqualTo((1, 2)));
            Assert.That(picture.Objects.OfType<SceneDrawable>().Single().FrameFit.Value, Is.EqualTo(FrameFit.Fit), "It is larger than the frame.");
            Assert.That(host.History.UndoCount, Is.EqualTo(undoCount + 1));
        });
    }

    [AvaloniaTest]
    public async Task A_scene_of_another_project_is_refused_with_the_reason()
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync();
        string other = System.IO.Path.Combine(TestShell.NewWorkspace("placed-scene-other"), "other.scene");
        CoreSerializer.StoreToUri(new Scene(320, 240, "Other"), new Uri(other));
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await DropAsync(host, other, asFile: true);
        await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty);

        Assert.Multiple(() =>
        {
            Assert.That(notifications.All.Single().Message, Is.EqualTo(Strings.AddElement_SceneNotInProject));
            Assert.That(host.Editor.Scene.Children, Is.Empty);
        });
    }

    private static async Task DropAsync(PreviewEditingHost host, string path, bool asFile)
    {
        TimelineTabView view = host.Window.GetVisualDescendants().OfType<TimelineTabView>().Single();
        var timeline = (TimelineTabViewModel)view.DataContext!;
        Panel panel = view.FindControl<Panel>("TimelinePanel")!;
        using var transfer = new DataTransfer();
        transfer.Add(asFile
            ? DataTransferItem.CreateFile((await host.Window.StorageProvider.TryGetFileFromPathAsync(path))!)
            : DataTransferItem.Create(BeutlDataFormats.Scene, path));
        var point = new Point(120, timeline.CalculateLayerTop(1) + 5);
        var over = new DragEventArgs(DragDrop.DragOverEvent, transfer, panel, point, KeyModifiers.None);
        panel.RaiseEvent(over);
        Assert.That(over.DragEffects, Is.EqualTo(DragDropEffects.Copy));
        var drop = new DragEventArgs(DragDrop.DropEvent, transfer, panel, point, KeyModifiers.None);
        panel.RaiseEvent(drop);
        Assert.That(drop.Handled, Is.True);
    }

    // On layer 1 from 1 s on, starting at 1.5 s of a scene that has a box in the middle.
    private static async Task<(Scene Placed, Element Element)> PlaceAsync(EditViewModel editor)
    {
        Scene placed = AddScene(editor, "Placed", PreviewEditingHost.FrameWidth, PreviewEditingHost.FrameHeight);
        AddElement(placed, PreviewEditingHost.Rect(300, 200));
        var placement = new SceneDrawable
        {
            ReferencedScene = { Expression = new ReferenceExpression<Scene?>(placed.Id.Value) },
            OffsetPosition = { Value = MediaTime.FromSeconds(1.5) },
        };
        ElementAddResult result = await TestShell.AddElementAsync(editor, () => placement, MediaTime.FromSeconds(1), MediaTime.FromSeconds(4), 1);
        return (placed, result.Elements.Single());
    }

    private static Scene AddScene(EditViewModel editor, string name, int width = 320, int height = 240)
    {
        var scene = new Scene(width, height, name)
        {
            Uri = new Uri(System.IO.Path.Combine(TestShell.ProjectRoot(editor), name, $"{name}.scene")),
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        CoreSerializer.StoreToUri(scene, scene.Uri);
        using (TestShell.Editor.SuppressProjectItemActivation())
            editor.Scene.FindHierarchicalParent<Project>()!.Items.Add(scene);
        return scene;
    }

    private static void AddElement(Scene scene, EngineObject content)
    {
        string folder = System.IO.Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        var element = new Element
        {
            Uri = new Uri(System.IO.Path.Combine(folder, $"{Guid.NewGuid():N}.layer")),
            Length = { Value = scene.Duration.Value },
        };
        element.AddObject(content);
        scene.Children.Add(element);
        CoreSerializer.StoreToUri(scene, scene.Uri);
    }

    private static void Seek(EditViewModel editor, double seconds)
        => editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(seconds));

    private static MediaTime CurrentTime(Scene scene)
    {
        Assert.That(TestShell.Editor.TryGetTabItem(scene, out EditorTabItem? tab), Is.True);
        return ((EditViewModel)tab!.Context.Value).GetRequiredService<IEditorClock>().CurrentTime.Value;
    }
}
