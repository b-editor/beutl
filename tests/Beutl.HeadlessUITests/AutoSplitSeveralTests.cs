using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor.Components.AutoSplitTab.ViewModels;
using Beutl.Editor.Components.AutoSplitTab.Views;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// Several elements that were selected together.
[TestFixture]
public sealed class AutoSplitSeveralTests
{
    [AvaloniaTest]
    public async Task All_selected_elements_are_split_in_one_step_without_those_that_cannot_be()
    {
        var (project, scene, editor) = await TestShell.OpenNewSceneAsync("auto-split-several");
        Scene silence = CreateSilence(project, editor);
        Element first = Add(editor, 0, new SceneSound { ReferencedScene = { Value = silence } });
        Element unreadable = Add(editor, 12, new SourceSound { Source = { Value = SoundSource.Open(Path.Combine(TestShell.ProjectRoot(editor), "gone.wav")) } });
        Element locked = Add(editor, 24, new SceneSound { ReferencedScene = { Value = silence } });
        Element last = Add(editor, 36, new SceneSound { ReferencedScene = { Value = silence } });
        locked.IsLocked.Value = true;
        editor.HistoryManager.Commit("Setup");
        int undoCount = editor.HistoryManager.UndoCount;
        using var tab = new AutoSplitTabViewModel(editor);

        tab.Show([first, unreadable, locked, last], last);
        AutoSplitBatch batch = tab.Current.Value!;
        Assert.That(batch.CanApply.Value, Is.False, "not while some of them are still to be analyzed");
        await ReadAsync(batch);
        Assert.Multiple(() =>
        {
            Assert.That(batch.Items.Select(item => item.Element), Is.EqualTo(new[] { first, unreadable, last }));
            Assert.That(tab.Title.Value, Is.EqualTo(string.Format(Strings.LevelVolume_ElementCount, 3)));
            Assert.That(batch.Items[1].HasFailed.Value, Is.True);
            Assert.That(batch.Items[1].Note.Value, Is.EqualTo(Strings.AutoSplit_Unreadable));
            Assert.That(batch.Status.Value, Does.StartWith("2").And.Contain("2 "));
            Assert.That(batch.Problem.Value, Is.EqualTo(string.Format(Strings.AutoSplit_UnreadableCount, 1)));
            Assert.That(batch.CanApply.Value, Is.True);
        });

        // One setting is for all of them.
        tab.Silence.ThresholdDb.Value = -60;
        Assert.That(batch.Status.Value, Is.EqualTo(Strings.SilenceSplit_None));
        Assert.That(batch.CanApply.Value, Is.False);
        tab.Silence.ThresholdDb.Value = -40;

        await tab.ApplyAsync().WaitAsync(TestLimits.Hang);
        Assert.Multiple(() =>
        {
            Assert.That(batch.Status.Value, Is.EqualTo(Strings.Completed));
            Assert.That(batch.CanApply.Value, Is.False, "what was found is not applied twice");
            Assert.That(scene.Children, Has.Count.EqualTo(8), "three parts of two elements");
            Assert.That(unreadable.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(locked.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        });
        editor.HistoryManager.Undo();
        Assert.That(scene.Children, Is.EquivalentTo(new[] { first, unreadable, locked, last }));
    }

    // Also with the wheel as it comes, which pans a waveform.
    [AvaloniaTest]
    public async Task The_wheel_scrolls_rows_that_do_not_fit()
    {
        var (project, _, editor) = await TestShell.OpenNewSceneAsync("auto-split-wheel");
        Scene silence = CreateSilence(project, editor);
        Element[] elements = [.. Enumerable.Range(0, 8).Select(index => Add(editor, index * 12, new SceneSound { ReferencedScene = { Value = silence } }))];
        using var tab = new AutoSplitTabViewModel(editor);
        tab.Show(elements, elements[0]);
        await ReadAsync(tab.Current.Value!);
        var view = new AutoSplitTabView(static _ => false) { DataContext = tab };
        var window = new Window { Content = view, Width = 357, Height = 396 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(5);
            ScrollViewer rows = view.FindControl<ScrollViewer>("RowsScroll")!;

            window.MouseWheel(rows.TranslatePoint(new Point(100, 60), window)!.Value, new Vector(0, -1));
            HeadlessTestHelpers.Render(5);

            Assert.That(rows.Offset.Y, Is.GreaterThan(0));
        }
        finally
        {
            window.Close();
        }
    }

    // Two recordings that fade into each other are both analyzed.
    [AvaloniaTest]
    public async Task Linked_elements_that_overlap_a_little_are_all_analyzed()
    {
        var (project, scene, editor) = await TestShell.OpenNewSceneAsync("auto-split-fade");
        Scene silence = CreateSilence(project, editor);
        Element[] elements = [.. Enumerable.Range(0, 2).Select(index => Add(editor, index * 9, new SceneSound { ReferencedScene = { Value = silence } }, index))];
        scene.Groups.Add([.. elements.Select(element => element.Id.Value)]);
        using var tab = new AutoSplitTabViewModel(editor);

        tab.Show(elements, elements[0]);

        Assert.That(tab.Current.Value!.Items.Select(item => item.Element), Is.EqualTo(elements));
    }

    // Two microphones of one recording.
    [AvaloniaTest]
    public async Task Linked_elements_over_each_other_are_analyzed_one_by_one_once_they_are_not_cut_together()
    {
        var (project, scene, editor) = await TestShell.OpenNewSceneAsync("auto-split-linked");
        Scene silence = CreateSilence(project, editor);
        Element[] elements = [.. Enumerable.Range(0, 2).Select(layer => Add(editor, 0, new SceneSound { ReferencedScene = { Value = silence } }, layer))];
        scene.Groups.Add([.. elements.Select(element => element.Id.Value)]);
        using var tab = new AutoSplitTabViewModel(editor);

        tab.Show(elements, elements[1]);
        Assert.That(tab.Target, Is.SameAs(elements[1]), "its cuts are for both");

        tab.Silence.IncludeLinked.Value = false;
        Assert.That(tab.Current.Value!.Items.Select(item => item.Element), Is.EqualTo(elements));
        await ReadAsync(tab.Current.Value!);
        Assert.That(tab.Current.Value!.CanApply.Value, Is.True);

        tab.Silence.IncludeLinked.Value = true;
        Assert.That(tab.Target, Is.SameAs(elements[1]));
    }

    [AvaloniaTest]
    public async Task A_click_shows_one_of_them_large_and_another_shows_it_as_a_row_again()
    {
        var (project, _, editor) = await TestShell.OpenNewSceneAsync("auto-split-rows");
        Scene silence = CreateSilence(project, editor);
        Element[] elements = [.. Enumerable.Range(0, 3).Select(index => Add(editor, index * 12, new SceneSound { ReferencedScene = { Value = silence } }))];
        using var tab = new AutoSplitTabViewModel(editor);
        tab.Show(elements, elements[0]);
        AutoSplitBatch batch = tab.Current.Value!;
        await ReadAsync(batch);
        var view = new AutoSplitTabView { DataContext = tab };
        // As large as the panel beside the preview in a window of 1440 x 900.
        var window = new Window { Content = view, Width = 357, Height = 396 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(5);
            AutoSplitPreview[] rows = Rows();
            Assert.That(rows, Has.Length.EqualTo(3));
            Assert.That(rows.Select(row => row.Bounds.Height), Is.All.EqualTo(48));
            AssertFits();

            Click(rows[1]);
            Assert.That(batch.Items.Select(item => item.IsOpen.Value), Is.EqualTo(new[] { false, true, false }));
            Assert.That(rows[1].FindControl<Button>("ZoomInButton")!.IsEffectivelyVisible, Is.True);
            AssertFits();
            // The pointer zooms the one that is large.
            window.MouseWheel(rows[1].TranslatePoint(new Point(100, 60), window)!.Value, new Vector(0, 2), RawInputModifiers.Control);
            HeadlessTestHelpers.Render(3);
            Assert.That(batch.Items[1].Analysis.CanZoomOut, Is.True);
            Assert.That(batch.Items[0].Analysis.CanZoomOut || batch.Items[2].Analysis.CanZoomOut, Is.False);

            batch.Toggle(batch.Items[1]);
            HeadlessTestHelpers.Render(3);
            Assert.That(rows[1].Bounds.Height, Is.EqualTo(48));
            Assert.That(batch.Items[1].Analysis.CanZoomOut, Is.False, "a row shows all of its element");

            AutoSplitPreview[] Rows() => [.. view.GetVisualDescendants().OfType<AutoSplitPreview>().Where(row => row is { IsAlone: false, IsEffectivelyVisible: true })];

            void Click(Control row) => HeadlessTestHelpers.Click(row, new Point(40, 10), MouseButton.Left, move: true, ticks: 5);

            // The settings and the button stay in sight.
            void AssertFits()
            {
                foreach (string name in new[] { "ModeBox", "ApplyButton" })
                {
                    Control control = view.FindControl<Control>(name)!;
                    Assert.That(control.TranslatePoint(new Point(0, control.Bounds.Height), window)!.Value.Y, Is.LessThanOrEqualTo(window.Height), name);
                }

                Assert.That(view.FindControl<ScrollViewer>("BodyScroll")!.Extent.Height,
                    Is.LessThanOrEqualTo(view.FindControl<ScrollViewer>("BodyScroll")!.Viewport.Height));
            }
        }
        finally
        {
            window.Close();
        }
    }

    // Waits for all of them, and gives those that could be read a silence of 3 seconds.
    private static async Task ReadAsync(AutoSplitBatch batch)
    {
        await HeadlessTestHelpers.WaitUntilAsync(() => batch.Items.All(item => !item.IsReading.Value));
        foreach (SilenceSplitViewModel analysis in batch.Items.Select(item => item.Analysis).OfType<SilenceSplitViewModel>().Where(item => !item.HasFailed))
        {
            analysis.SetWaveform([.. Enumerable.Range(0, 500).Select(index =>
                new WaveformChunk(index, index is >= 100 and < 250 ? -0.005f : -0.5f, index is >= 100 and < 250 ? 0.005f : 0.5f))]);
        }
    }

    private static Element Add(EditViewModel editor, double start, Sound sound, int layer = 0)
    {
        var element = new Element { Start = { Value = MediaTime.FromSeconds(start) }, Length = { Value = MediaTime.FromSeconds(10) }, ZIndex = { Value = layer } };
        element.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), $"{element.Id.Value:N}.belm"));
        element.Name.Value = $"Narration {start}.wav";
        element.Objects.Add(sound);
        editor.Scene.AddChild(element, ElementOverlapHandling.Auto, true);
        return element;
    }

    // A scene with nothing in it, which is silent and can be read. In a folder of its own, as a scene takes the elements beside it.
    private static Scene CreateSilence(Project project, EditViewModel editor)
    {
        var scene = new Scene(100, 100, "silence")
        {
            Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "silence", "silence.scene")),
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        CoreSerializer.StoreToUri(scene, scene.Uri);
        project.Items.Add(scene);
        return scene;
    }
}
