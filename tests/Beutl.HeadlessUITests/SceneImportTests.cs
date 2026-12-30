using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SceneImportTests
{
    [AvaloniaTest]
    public async Task File_tab_places_picture_and_sound_together(
        [Values] bool blockPicture, [Values] bool blockSound, [Values(5, 2, 11, 12, 13)] int second)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-import", duration: MediaTime.FromSeconds(16));
        if (blockPicture) Block(scene, 0, second);
        if (blockSound) Block(scene, 1, second);
        var before = scene.Children.Select(e => (e, e.Range, e.ZIndex.Value)).ToArray();
        MediaTime start = MediaTime.FromSeconds(2);
        MediaTime duration = MediaTime.FromSeconds(10);
        // The file tab starts above anything at the playhead. Both rows must then fit for the full duration.
        var expected = ElementPlacementHelper.FindFreeAnchor(scene,
            new TimeRange(start, duration), new HashSet<int> { 0, 1 }, new HashSet<int>(),
            start, PlayheadPlacement.FindLayer(scene, start));

        await ImportAsync(editor, withSound: true);
        if (HeadlessCapture.IsRequested && blockPicture && !blockSound && second == 5)
        {
            var timeline = editor.FindToolTab<TimelineTabViewModel>()!;
            timeline.Options.Value = timeline.Options.Value with { Scale = 0.6f, Offset = System.Numerics.Vector2.Zero };
            var view = new TimelineTabView { DataContext = timeline };
            var window = new Window { Content = view, Width = 1600, Height = 220 };
            window.Show();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(SceneImportTests), "timeline");
            TimelineTestHost.Close(view, window);
        }
        Element picture = scene.Children.Single(e => e.Objects.Any(o => o is SceneDrawable));
        Element sound = scene.Children.Single(e => e.Objects.Any(o => o is SceneSound));
        Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedElements, Is.EqualTo(new[] { picture }));
        CheckPair();
        Assert.That(editor.HistoryManager.Undo(), Is.True);
        Assert.That(scene.Children.Select(e => (e, e.Range, e.ZIndex.Value)), Is.EquivalentTo(before));
        Assert.That(scene.Groups, Is.Empty);
        Assert.That(editor.HistoryManager.Redo(), Is.True);
        CheckPair();

        void CheckPair()
        {
            Assert.That(scene.Children, Is.EquivalentTo(before.Select(item => item.e).Append(picture).Append(sound)));
            Assert.That(scene.Groups.Single(), Is.EquivalentTo(new[] { picture.Id.Value, sound.Id.Value }));
            Assert.That((picture.Length.Value, sound.Length.Value), Is.EqualTo((duration, duration)));
            Assert.That((picture.Start.Value, picture.ZIndex.Value), Is.EqualTo(expected));
            Assert.That(sound.Start.Value, Is.EqualTo(picture.Start.Value));
            Assert.That(sound.ZIndex.Value, Is.EqualTo(picture.ZIndex.Value + 1));
            foreach (var (element, range, row) in before)
            {
                Assert.That((element.Range, element.ZIndex.Value), Is.EqualTo((range, row)));
                foreach (Element added in new[] { picture, sound })
                    Assert.That(added.ZIndex.Value == row && added.Range.Intersects(range), Is.False);
            }
        }
    }

    [AvaloniaTest]
    public async Task Silent_scene_still_fits_the_gap()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("silent-scene");
        Block(scene, 0, 5);
        await ImportAsync(editor, withSound: false);
        Element picture = scene.Children.Single(e => e.Objects.Any(o => o is SceneDrawable));
        Assert.That(scene.Children, Has.Count.EqualTo(2));
        Assert.That(scene.Groups, Is.Empty);
        Assert.That(picture.ZIndex.Value, Is.Zero);
        Assert.That(picture.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(picture.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
    }

    private static void Block(Scene scene, int layer, int second)
        => scene.Children.Add(new Element
        {
            Name = { Value = "Existing" },
            ZIndex = { Value = layer },
            Start = { Value = MediaTime.FromSeconds(second) },
            Length = { Value = MediaTime.FromSeconds(2) },
        });

    private static async Task ImportAsync(EditViewModel editor, bool withSound)
    {
        var source = new Scene(320, 240, "Opening")
        {
            Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "opening", "opening.scene")),
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        if (withSound)
            source.Children.Add(new Element { Length = { Value = source.Duration.Value }, Objects = { new SourceSound() } });
        using (TestShell.Editor.SuppressProjectItemActivation())
            editor.Scene.FindHierarchicalParent<Project>()!.Items.Add(source);
        using var browser = new FileBrowserTabViewModel(editor);
        await HeadlessTestHelpers.WaitUntilAsync(() => browser.SceneItems.Count == 1);
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(2));
        await browser.AddAsync([browser.SceneItems.Single()], new Border(), new CaptionTemplateChooser());
    }
}
