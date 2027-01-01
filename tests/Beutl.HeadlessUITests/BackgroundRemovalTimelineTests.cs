using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// The line along the bottom of an element whose removed background is being analyzed.
[TestFixture]
public sealed class BackgroundRemovalTimelineTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_line_fills_from_the_playhead_and_goes_when_the_analysis_is_done()
    {
        using var theme = new DarkBorderTheme();
        await TestReset.ResetShellAsync();
        using var host = new BackgroundRemovalTestHost();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("background-timeline");
        Element element = await AddVideoAsync(editor, scene, host, "cat", layer: 0, seconds: 4);
        Element other = await AddVideoAsync(editor, scene, host, "logo", layer: 1, seconds: 2);
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1200, Height = 800 };
        try
        {
            window.Show();
            var session = (BackgroundRemovalSession)editor.GetService(typeof(BackgroundRemovalSession))!;
            await WaitAsync(() => session.IsSettled && View(window, element) != null);
            // 40 of the 122 frames of the first element.
            host.Models.Allow(40);
            await WaitAsync(() => Parts(window, element) is [{ End: > 0.3 }]);
            HeadlessTestHelpers.Render(10);
            HeadlessCapture.SaveIfRequested(window, "BackgroundRemoval", "timeline");

            ElementView view = View(window, element)!;
            ElementAnalysisLine line = view.FindDescendantOfType<ElementAnalysisLine>()!;
            ElementKeyFrameMarks marks = view.FindDescendantOfType<ElementKeyFrameMarks>()!;
            Assert.Multiple(() =>
            {
                (double start, double end) = Parts(window, element)![0];
                Assert.That(start, Is.Zero);
                Assert.That(end, Is.EqualTo(40 / 120.0).Within(0.03));
                Assert.That(line.IsEffectivelyVisible, Is.True);
                Assert.That(line.Bounds.Height, Is.EqualTo(3));
                // The keyframes stay above the line.
                Assert.That(marks.Bounds.Bottom, Is.LessThanOrEqualTo(line.Bounds.Top + 0.5));
                // The one that waits shows a line with no more done than what the preview asked for at the playhead.
                Assert.That(Parts(window, other)!.Sum(part => part.End - part.Start), Is.LessThan(0.1));
            });

            host.Models.Open();
            await WaitAsync(() => Parts(window, element) == null && Parts(window, other) == null);
            Assert.That(line.IsEffectivelyVisible, Is.False);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // An edit in the scene that is shown is none of the scene that shows it.
    [AvaloniaTest]
    public async Task A_video_in_a_scene_that_is_shown_is_analyzed_once_its_background_is_removed()
    {
        using var host = new BackgroundRemovalTestHost();
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("background-nested");
        SourceVideo video = host.CreateVideoObject("cat");
        var inside = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        inside.AddObject(video);
        var nested = new Scene(320, 240, "nested")
        {
            Uri = UriHelper.CreateFromPath(Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, "nested", "nested.scene")),
            Children = { inside },
        };
        project.Items.Add(nested);
        await TestShell.AddElementAsync(
            editor, () => new SceneDrawable { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(nested.Id.Value) } },
            MediaTime.Zero, MediaTime.FromSeconds(1));
        var session = (BackgroundRemovalSession)editor.GetService(typeof(BackgroundRemovalSession))!;
        await WaitAsync(() => session.IsSettled);
        int before = session.GetActivities().Count;

        var effects = new FilterEffectGroup();
        effects.Children.Add(new BackgroundRemoval());
        video.FilterEffect.Value = effects;
        await WaitAsync(() => session.IsSettled && session.GetActivities().Count > 0);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.Zero);
            // The frames of the second and the two around its last one.
            Assert.That(session.GetActivities().Single().Wanted, Is.EqualTo(32));
            Assert.That(session.GetElementProgress(scene.Children.Single()), Is.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_scene_that_an_element_shows_twice_is_analyzed_for_both()
    {
        using var host = new BackgroundRemovalTestHost();
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("background-twice");
        SourceVideo video = host.CreateVideoObject("cat");
        ((FilterEffectGroup)video.FilterEffect.Value!).Children.Add(new BackgroundRemoval { ReduceFlicker = { Value = false } });
        var inside = new Element { Length = { Value = MediaTime.FromSeconds(4) } };
        inside.AddObject(video);
        // It is no scene of the project, whose own editor would want all of it.
        var nested = new Scene(320, 240, "nested")
        {
            Duration = { Value = MediaTime.FromSeconds(4) },
            Children = { inside },
        };
        await TestShell.AddElementAsync(
            editor,
            () =>
            {
                var group = new DrawableGroup();
                foreach (double offset in new[] { 0.0, 2.0 })
                {
                    group.Children.Add(new SceneDrawable
                    {
                        ReferencedScene = { Value = nested },
                        OffsetPosition = { Value = MediaTime.FromSeconds(offset) },
                    });
                }

                return group;
            },
            MediaTime.Zero, MediaTime.FromSeconds(1));
        var session = (BackgroundRemovalSession)editor.GetService(typeof(BackgroundRemovalSession))!;

        await WaitAsync(() => session.IsSettled && session.GetActivities().Count > 0);

        Assert.That(session.GetActivities().Single().Wanted, Is.EqualTo(60));
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_frame_with_clicks_has_a_mark_on_its_element_clear_of_the_line()
    {
        using var theme = new DarkBorderTheme();
        await TestReset.ResetShellAsync();
        using var host = new BackgroundRemovalTestHost(canPick: true);
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("background-marks");
        // Six frames, as CI takes some 0.4 s to follow two subjects to one and make its matte.
        Element element = await AddVideoAsync(editor, scene, host, "cat", layer: 0, seconds: 0.2);
        var timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.Options.Value = timeline.Options.Value with { Scale = TimelineOptions.MaxScale };
        var removal = (BackgroundRemoval)((FilterEffectGroup)((SourceVideo)element.Objects[0]).FilterEffect.Value!).Children.Single();
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1200, Height = 800 };
        try
        {
            window.Show();
            var session = (BackgroundRemovalSession)editor.GetService(typeof(BackgroundRemovalSession))!;
            await WaitAsync(() => session.IsSettled && View(window, element) != null);
            // The first frame, the one in the middle, and the first one again for another subject.
            removal.Subjects.Value = BackgroundRemovalSubjects.Picked;
            removal.Picks.Value = new BackgroundRemovalPicks(
            [
                new BackgroundRemovalPick(0, 0.3f, 0.5f, true, 0),
                new BackgroundRemovalPick(3, 0.3f, 0.5f, true, 0),
                new BackgroundRemovalPick(0, 0.7f, 0.5f, true, 1),
            ]);
            editor.HistoryManager.Commit(CommandNames.PickSubject);
            await WaitAsync(() => session.IsSettled && PickedAt(window, element) is { Count: 2 });
            HeadlessTestHelpers.Render(10);
            HeadlessCapture.SaveIfRequested(window, "BackgroundRemoval", "timeline-marks");

            ElementView view = View(window, element)!;
            ElementPickMarks dots = view.FindDescendantOfType<ElementPickMarks>()!;
            ElementAnalysisLine line = view.FindDescendantOfType<ElementAnalysisLine>()!;
            Assert.Multiple(() =>
            {
                Assert.That(PickedAt(window, element), Is.EqualTo(new[] { 0.0, 0.5 }).Within(1e-6));
                Assert.That(dots.IsEffectivelyVisible, Is.True);
                Assert.That(line.IsEffectivelyVisible, Is.True);
                Assert.That(dots.Bounds.Bottom, Is.LessThanOrEqualTo(line.Bounds.Top + 0.5), "The dots are above the line.");
                ElementKeyFrameMarks keys = view.FindDescendantOfType<ElementKeyFrameMarks>()!;
                Assert.That(
                    dots.Bounds.Center.Y + (ElementPickMarks.Diameter / 2),
                    Is.LessThanOrEqualTo(keys.Bounds.Center.Y - (ElementKeyFrameMarks.MarkSize / 2) + 0.5),
                    "A dot covers no mark of a keyframe at its frame.");
                // The one at the start is whole.
                Assert.That(ElementPickMarks.CenterAt(0, dots.Bounds.Width), Is.GreaterThanOrEqualTo(ElementPickMarks.Diameter / 2));
            });

            // The dots stay where they are once the line is gone, and go with the clicks that pick.
            host.Models.Open();
            await WaitAsync(() => Parts(window, element) == null);
            HeadlessTestHelpers.Render(10);
            HeadlessCapture.SaveIfRequested(window, "BackgroundRemoval", "timeline-marks-done");
            Assert.That(PickedAt(window, element), Has.Count.EqualTo(2));

            removal.Subjects.Value = BackgroundRemovalSubjects.All;
            editor.HistoryManager.Commit(CommandNames.PickSubject);
            await WaitAsync(() => PickedAt(window, element) == null);
            Assert.That(dots.IsEffectivelyVisible, Is.False);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static IReadOnlyList<double>? PickedAt(Window window, Element element)
        => (View(window, element)?.DataContext as ElementViewModel)?.MatteMarks.Value?.Frames;

    private static async Task<Element> AddVideoAsync(
        EditViewModel editor, Scene scene, BackgroundRemovalTestHost host, string name, int layer, double seconds)
    {
        await TestShell.AddElementAsync(
            editor,
            () =>
            {
                var video = host.CreateVideoObject(name);
                ((FilterEffectGroup)video.FilterEffect.Value!).Children.Add(new BackgroundRemoval());
                var opacity = new KeyFrameAnimation<float>();
                opacity.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } });
                opacity.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 50 } });
                video.Opacity.SetKeyFrameAnimation(opacity);
                return video;
            },
            MediaTime.Zero, MediaTime.FromSeconds(seconds), layer);
        Element element = scene.Children.Single(item => item.ZIndex.Value == layer);
        element.Name.Value = name;
        return element;
    }

    private static ElementView? View(Window window, Element element)
        => window.GetVisualDescendants().OfType<ElementView>()
            .FirstOrDefault(view => view.DataContext is ElementViewModel model && model.Model == element);

    private static IReadOnlyList<(double Start, double End)>? Parts(Window window, Element element)
        => (View(window, element)?.DataContext as ElementViewModel)?.AnalyzedParts.Value;

    private static Task WaitAsync(Func<bool> condition)
        => HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return condition();
        }, BackgroundRemovalTestHost.Limit);
}
