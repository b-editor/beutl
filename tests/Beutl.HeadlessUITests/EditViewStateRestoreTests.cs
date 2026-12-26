using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

public class EditViewStateRestoreTests
{
    [AvaloniaTest]
    [TestCase("{", null)]
    [TestCase("[]", null)]
    [TestCase("null", null)]
    [TestCase("{}", typeof(InvalidOperationException))]
    [TestCase("{}", typeof(OperationCanceledException))]
    public async Task A_layout_that_cannot_be_restored_opens_the_scene_and_is_replaced_on_close(
        string content,
        Type? failure
    )
    {
        string stateFile = await OpenAndClose(content, failure);

        Assert.That(JsonNode.Parse(File.ReadAllText(stateFile))?["scale"], Is.Not.Null);
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(stateFile)!, "*.corrupt-*"), Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_layout_file_that_cannot_be_read_is_not_replaced_in_that_session()
    {
        const string Content = """{"scale":2}""";
        string stateFile = await OpenAndClose(Content, failure: null, lockWhileOpening: true);

        Assert.That(File.ReadAllText(stateFile), Is.EqualTo(Content));
    }

    // The layout file belongs to the project, so its playhead and beat offset read on its frame grid (#2885).
    [AvaloniaTest]
    public async Task The_saved_playhead_and_beat_offset_read_on_the_frame_grid()
    {
        string workspace = TestShell.NewWorkspace("view-state-" + Guid.NewGuid().ToString("N"));
        var scene = new Scene(320, 180, "view-state") { Uri = new Uri(Path.Combine(workspace, "main.scene")) };
        string stateFile = Path.Combine(EditorConstants.GetViewStateDirectory(scene.Uri), "main.config");
        File.WriteAllText(
            stateFile,
            """{"current-time":"00:00:01.0333333","bpm-grid":{"offset":"00:00:01.0333333"}}"""
        );
        var extensions = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var editor = new EditViewModel(
            scene,
            extensions,
            new EditorService(extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions)
        );
        try
        {
            MediaTime frame = MediaTime.FromFrames(31, new Rational(30));
            var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
            var options = (ITimelineOptionsProvider)editor.GetService(typeof(ITimelineOptionsProvider))!;

            Assert.Multiple(() =>
            {
                Assert.That(clock.CurrentTime.Value, Is.EqualTo(frame));
                Assert.That(options.Options.Value.BpmGrid.Offset, Is.EqualTo(frame));
            });
        }
        finally
        {
            await editor.DisposeAsync();
        }
    }

    // Before scenes saved their beat grid, the view state held it (#5745): a scene without one takes it from there, without
    // an undo step, and the view state keeps only whether the grid shows.
    [AvaloniaTest]
    public async Task A_beat_grid_in_an_old_view_state_moves_into_a_scene_that_has_none()
    {
        string workspace = TestShell.NewWorkspace("view-state-bpm-" + Guid.NewGuid().ToString("N"));
        var scene = new Scene(320, 180, "view-state") { Uri = new Uri(Path.Combine(workspace, "main.scene")) };
        string stateFile = Path.Combine(EditorConstants.GetViewStateDirectory(scene.Uri), "main.config");
        File.WriteAllText(
            stateFile,
            """{"bpm-grid":{"bpm":140,"subdivisions":2,"offset":"00:00:00.5000000","is-enabled":true}}"""
        );
        var extensions = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var editor = new EditViewModel(
            scene,
            extensions,
            new EditorService(extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions)
        );
        try
        {
            var options = (ITimelineOptionsProvider)editor.GetService(typeof(ITimelineOptionsProvider))!;
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(scene.Bpm.Value, Is.EqualTo(140));
                Assert.That(scene.BeatSubdivisions.Value, Is.EqualTo(2));
                Assert.That(scene.BeatOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
                Assert.That(
                    options.Options.Value.BpmGrid,
                    Is.EqualTo(new BpmGridOptions(140, 2, MediaTime.FromSeconds(0.5), true))
                );
                Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            });
        }
        finally
        {
            await editor.DisposeAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_scene_that_saved_its_beat_grid_keeps_it_over_an_old_view_state()
    {
        string workspace = TestShell.NewWorkspace("view-state-bpm-saved-" + Guid.NewGuid().ToString("N"));
        var saved = new Scene(320, 180, "view-state");
        saved.Bpm.Value = 90;
        var scene = (Scene)
            Beutl.Serialization.CoreSerializer.DeserializeFromJsonObject(
                Beutl.Serialization.CoreSerializer.SerializeToJsonObject(
                    saved,
                    new Beutl.Serialization.CoreSerializerOptions
                    {
                        Mode = Beutl.Serialization.CoreSerializationMode.EmbedReferencedObjects,
                    }
                ),
                typeof(Scene)
            );
        scene.Uri = new Uri(Path.Combine(workspace, "main.scene"));
        string stateFile = Path.Combine(EditorConstants.GetViewStateDirectory(scene.Uri), "main.config");
        File.WriteAllText(stateFile, """{"bpm-grid":{"bpm":140,"is-enabled":true}}""");
        var extensions = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var editor = new EditViewModel(
            scene,
            extensions,
            new EditorService(extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions)
        );
        try
        {
            var options = (ITimelineOptionsProvider)editor.GetService(typeof(ITimelineOptionsProvider))!;
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(scene.Bpm.Value, Is.EqualTo(90));
                Assert.That(options.Options.Value.BpmGrid.Bpm, Is.EqualTo(90));
                Assert.That(options.Options.Value.BpmGrid.IsEnabled, Is.True);
                Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            });
        }
        finally
        {
            await editor.DisposeAsync();
        }
    }

    // A grid moved in from an older view state reaches the scene's file only when the scene saves, so the view state
    // written meanwhile stays one the next open reads again; a scene that moved nothing in marks its view state.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task The_view_state_is_marked_once_the_scene_can_hold_the_grid(bool migrates)
    {
        string workspace = TestShell.NewWorkspace("view-state-bpm-mark-" + Guid.NewGuid().ToString("N"));
        var scene = new Scene(320, 180, "view-state") { Uri = new Uri(Path.Combine(workspace, "main.scene")) };
        string stateFile = Path.Combine(EditorConstants.GetViewStateDirectory(scene.Uri), "main.config");
        if (migrates)
            File.WriteAllText(
                stateFile,
                """{"bpm-grid":{"bpm":140,"subdivisions":2,"offset":"00:00:00.5000000","is-enabled":true}}"""
            );
        var extensions = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var editor = new EditViewModel(
            scene,
            extensions,
            new EditorService(extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions)
        );
        try
        {
            HeadlessTestHelpers.Settle();
            editor.SaveViewState();
            var grid = JsonNode.Parse(File.ReadAllText(stateFile))!["bpm-grid"]!.AsObject();
            Assert.Multiple(() =>
            {
                Assert.That(grid["bpm"]!.GetValue<double>(), Is.EqualTo(migrates ? 140 : 120));
                Assert.That(grid.ContainsKey("in-scene"), Is.EqualTo(!migrates));
            });
        }
        finally
        {
            await editor.DisposeAsync();
        }
    }

    // A view state written since scenes hold the grid keeps a copy for older versions only. A scene saved back to the
    // default grid, as an agent's file session can do, keeps it.
    [AvaloniaTest]
    public async Task A_view_state_written_since_scenes_hold_the_grid_is_not_read_back_in()
    {
        string workspace = TestShell.NewWorkspace("view-state-bpm-copy-" + Guid.NewGuid().ToString("N"));
        var scene = (Scene)
            Beutl.Serialization.CoreSerializer.DeserializeFromJsonObject(
                Beutl.Serialization.CoreSerializer.SerializeToJsonObject(
                    new Scene(320, 180, "view-state"),
                    new Beutl.Serialization.CoreSerializerOptions
                    {
                        Mode = Beutl.Serialization.CoreSerializationMode.EmbedReferencedObjects,
                    }
                ),
                typeof(Scene)
            );
        scene.Uri = new Uri(Path.Combine(workspace, "main.scene"));
        string stateFile = Path.Combine(EditorConstants.GetViewStateDirectory(scene.Uri), "main.config");
        File.WriteAllText(
            stateFile,
            """{"bpm-grid":{"bpm":140,"subdivisions":2,"offset":"00:00:00.5000000","is-enabled":true,"in-scene":true}}"""
        );
        var extensions = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var editor = new EditViewModel(
            scene,
            extensions,
            new EditorService(extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions)
        );
        try
        {
            var options = (ITimelineOptionsProvider)editor.GetService(typeof(ITimelineOptionsProvider))!;
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(scene.Bpm.Value, Is.EqualTo(120));
                Assert.That(scene.BeatSubdivisions.Value, Is.EqualTo(4));
                Assert.That(scene.BeatOffset.Value, Is.EqualTo(MediaTime.Zero));
                Assert.That(
                    options.Options.Value.BpmGrid,
                    Is.EqualTo(new BpmGridOptions(120, 4, MediaTime.Zero, true))
                );
            });
        }
        finally
        {
            await editor.DisposeAsync();
        }
    }

    // The flyouts edit the timeline options; the grid they set belongs to the scene, as one undo step, and an edit of the
    // scene, such as an agent's, shows on the timeline.
    [AvaloniaTest]
    public async Task The_bpm_flyout_writes_the_scene_as_one_undo_step_and_the_timeline_follows_the_scene()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("beat-grid-undo");
        var options = ((ITimelineOptionsProvider)editor.GetService(typeof(ITimelineOptionsProvider))!).Options;
        int undoCount = editor.HistoryManager.UndoCount;

        options.Value = options.Value with { BpmGrid = new BpmGridOptions(140, 2, MediaTime.FromSeconds(0.5), true) };
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(scene.Bpm.Value, Is.EqualTo(140));
            Assert.That(scene.BeatSubdivisions.Value, Is.EqualTo(2));
            Assert.That(scene.BeatOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        });

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(scene.Bpm.Value, Is.EqualTo(120));
            Assert.That(options.Value.BpmGrid, Is.EqualTo(new BpmGridOptions(120, 4, MediaTime.Zero, true)));
        });

        scene.Bpm.Value = 90;
        HeadlessTestHelpers.Settle();
        Assert.That(options.Value.BpmGrid.Bpm, Is.EqualTo(90));
    }

    // The flyout applies each change at once, and its cancel button puts the first values back: its changes are one undo
    // step when it closes, and a cancel leaves none and keeps the redo history.
    [AvaloniaTest]
    public async Task The_bpm_flyouts_live_changes_make_one_undo_step_and_a_cancel_none()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("beat-grid-flyout");
        var options = ((ITimelineOptionsProvider)editor.GetService(typeof(ITimelineOptionsProvider))!).Options;
        BpmGridOptions initial = options.Value.BpmGrid;
        int undoCount = editor.HistoryManager.UndoCount;

        var edit = new TimelineHelper.BpmGridEdit(options, editor);
        edit.Apply(initial with { Bpm = 130 });
        edit.Apply(initial with { Bpm = 135 });
        edit.Apply(initial with { Bpm = 140, Subdivisions = 2 });
        edit.Close();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(scene.Bpm.Value, Is.EqualTo(140));
            Assert.That(scene.BeatSubdivisions.Value, Is.EqualTo(2));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        });

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        int redoCount = editor.HistoryManager.RedoCount;
        Assert.That(scene.Bpm.Value, Is.EqualTo(120));

        var cancelled = new TimelineHelper.BpmGridEdit(options, editor);
        cancelled.Apply(initial with { Bpm = 150 });
        Assert.That(scene.Bpm.Value, Is.EqualTo(150));
        cancelled.Apply(initial);
        cancelled.Close();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(scene.Bpm.Value, Is.EqualTo(120));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
            Assert.That(editor.HistoryManager.RedoCount, Is.EqualTo(redoCount));
        });
    }

    // The scroll viewer reports its first offset on its first layout, which must not replace the saved one.
    [AvaloniaTest]
    public async Task A_reopened_scene_shows_the_timeline_where_it_was_scrolled()
    {
        (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("view-state-scroll");
        var saved = new Vector2(1200, 300);
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.Options.Value = timeline.Options.Value with { Offset = saved };
        await editor.SaveAsync();

        editor = await TestShell.ReopenAsync(project.Uri!.LocalPath);
        timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            Assert.Multiple(() =>
            {
                Assert.That(timeline.Options.Value.Offset, Is.EqualTo(saved));
                Assert.That(
                    view.FindControl<ScrollViewer>("ContentScroll")!.Offset,
                    Is.EqualTo(new Avalonia.Vector(saved.X, saved.Y))
                );
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Opens a scene whose layout file holds content, with a default tool tab that throws failure, and closes it.
    private static async Task<string> OpenAndClose(string content, Type? failure, bool lockWhileOpening = false)
    {
        string workspace = TestShell.NewWorkspace("view-state-" + Guid.NewGuid().ToString("N"));
        var scene = new Scene(320, 180, "view-state") { Uri = new Uri(Path.Combine(workspace, "main.scene")) };
        string stateFile = Path.Combine(EditorConstants.GetViewStateDirectory(scene.Uri), "main.config");
        File.WriteAllText(stateFile, content);
        var extensions = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        if (failure != null)
            extensions.AddExtensions(1, [new FailingToolTabExtension((Exception)Activator.CreateInstance(failure)!)]);

        EditViewModel editor;
        using (lockWhileOpening ? new FileStream(stateFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            editor = new EditViewModel(
                scene,
                extensions,
                new EditorService(extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions)
            );
        await editor.DisposeAsync();
        return stateFile;
    }

    private sealed class FailingToolTabExtension(Exception failure) : ToolTabExtension
    {
        public override string Name => "Failing test tool";

        public override string DisplayName => "Failing test tool";

        public override bool CanMultiple => false;

        public override bool OpenByDefault => true;

        public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control) =>
            throw failure;

        public override bool TryCreateContext(
            IEditorContext editorContext,
            [NotNullWhen(true)] out IToolContext? context
        ) => throw failure;
    }
}
