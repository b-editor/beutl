using System.Reactive.Subjects;
using Avalonia.Headless.NUnit;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// Rendered frames outlive the memory, the editor and an edit that is undone.
[NonParallelizable]
[TestFixture]
public sealed class StoredFramesTests
{
    private const int Rate = RenderAndPlayTests.Rate;
    private static readonly TimeSpan s_timeout = TestLimits.Hang;

    private BehaviorSubject<long> _limit = null!;
    private BehaviorSubject<string> _folder = null!;
    private FrameStore _store = null!;
    private Func<FrameStore>? _factory;

    private static EditorConfig Config => TestShell.Configuration.EditorConfig;

    [SetUp]
    public void SetUp()
    {
        _folder = new BehaviorSubject<string>(NewFolder());
        _limit = new BehaviorSubject<long>(long.MaxValue);
        _store = new FrameStore(_folder, _limit, static _ => long.MaxValue);
        _factory = TestShell.Editor.FrameStoreFactory;
        TestShell.Editor.FrameStoreFactory = () => _store;
    }

    [TearDown]
    public async Task TearDown()
    {
        await TestReset.ResetShellAsync();
        TestShell.Editor.FrameStoreFactory = _factory;
        Config.FrameCacheScale.Value = FrameCacheConfigScale.FitToPreviewer;
        _store.Dispose();
    }

    [AvaloniaTest]
    public async Task They_are_there_when_the_project_is_opened_again()
    {
        (Project project, EditViewModel editor) = await OpenEditor();
        await Render(editor, 4, 12);
        editor.Player.SkippedFrames.Restore(new Rational(Rate), [(5, 10)]);

        editor = await Reopen(project);

        await Until(() => !editor.Player.SkippedFrames.IsEmpty);
        Assert.Multiple(() =>
        {
            Assert.That(GetReady(editor), Is.EqualTo(new[] { (4, 8) }));
            Assert.That(editor.Player.SkippedFrames.GetRanges(), Is.EqualTo(new[] { (5, 10) }));
        });
        int rendered = 0;
        // The paused preview draws the first one and the last one itself.
        using (RenderedFrameProbe.OnFrame(frame =>
        {
            if (frame is > 4 and < 11) Interlocked.Increment(ref rendered);
        }))
        {
            await Render(editor, 4, 12);
        }

        Assert.That(rendered, Is.Zero);
    }

    [AvaloniaTest]
    public async Task They_are_not_used_when_a_file_of_the_scene_has_changed_meanwhile()
    {
        (Project project, EditViewModel editor) = await OpenEditor();
        await Render(editor, 4, 12);
        string element = editor.Scene.Children.Single().Uri!.LocalPath;
        string path = project.Uri!.LocalPath;
        await Close();
        Assert.That(_store.TotalBytes, Is.GreaterThan(0));
        File.AppendAllText(element, "\n");

        editor = await TestShell.ReopenAsync(path);

        await Until(() => _store.TotalBytes == 0);
        Assert.That(GetReady(editor), Is.Empty);
    }

    [AvaloniaTest]
    public async Task They_are_not_used_when_the_media_of_a_scene_that_is_shown_in_it_have_changed_meanwhile()
    {
        (Project project, EditViewModel editor) = await OpenEditor();
        string folder = Path.Combine(TestShell.ProjectRoot(editor), "Inner"), picture = Path.Combine(folder, "picture.png");
        var inner = new Scene(64, 36, "Inner") { Uri = new Uri(Path.Combine(folder, "Inner.scene")), Duration = { Value = Time(20) } };
        var element = new Element { Uri = new Uri(Path.Combine(folder, "picture.layer")), Length = { Value = Time(20) } };
        Directory.CreateDirectory(folder);
        WritePicture(picture, 64);
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(picture) } });
        CoreSerializer.StoreToUri(element, element.Uri);
        inner.Children.Add(element);
        CoreSerializer.StoreToUri(inner, inner.Uri);
        using (TestShell.Editor.SuppressProjectItemActivation())
            project.Items.Add(inner);
        CoreSerializer.StoreToUri(project, project.Uri!);
        await TestShell.AddElementAsync(editor, () => new SceneDrawable { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(inner.Id.Value) } },
            Time(0), Time(20), layer: 1);
        await TestShell.WaitForAutoSavesAsync(editor);
        await Render(editor, 4, 12);

        editor = await ReopenAsync();
        await Until(() => GetReady(editor).SequenceEqual([(4, 8)]));

        await Close();
        WritePicture(picture, 32);
        editor = await ReopenAsync();
        await Until(() => _store.TotalBytes == 0);
        Assert.That(GetReady(editor), Is.Empty);

        async Task<EditViewModel> ReopenAsync()
        {
            string file = project.Uri!.LocalPath;
            await Close();
            await _store.FlushAsync();
            await TestShell.Project.OpenProject(file);
            TestShell.Editor.ActivateTabItem(TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single(static scene => scene.Name.Value != "Inner"));
            var opened = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            opened.Player.RestTime = s_timeout;
            return opened;
        }
    }

    // The editor goes on showing what it has opened.
    [AvaloniaTest]
    public async Task They_are_not_used_when_a_picture_was_replaced_while_it_was_shown()
    {
        (Project project, EditViewModel editor) = await OpenEditor();
        string picture = Path.Combine(TestShell.ProjectRoot(editor), "picture.png");
        WritePicture(picture, 64);
        await TestShell.AddElementAsync(editor, () => new SourceImage { Source = { Value = ImageSource.Open(picture) } }, Time(0), Time(20), layer: 1);
        await TestShell.WaitForAutoSavesAsync(editor);
        await Render(editor, 4, 12);
        editor = await Reopen(project);
        await Until(() => GetReady(editor).SequenceEqual([(4, 8)]));

        WritePicture(picture, 32);
        // Something new to say about the scene.
        editor.Player.SkippedFrames.Restore(new Rational(Rate), [(15, 20)]);
        editor = await Reopen(project);

        await Until(() => _store.TotalBytes == 0);
        Assert.That(GetReady(editor), Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_disk_that_does_not_answer_holds_up_no_rendering_that_is_canceled()
    {
        using var answers = new ManualResetEventSlim();
        int asked = 0;
        using var store = new FrameStore(_folder, _limit, _ =>
        {
            if (Interlocked.Increment(ref asked) > 1) answers.Wait(s_timeout);
            return long.MaxValue;
        })
        { MaxPendingBytes = 0 };
        TestShell.Editor.FrameStoreFactory = () => store;
        (_, EditViewModel editor) = await OpenEditor();
        FrameCacheBudget budget = editor.EditorService.FrameCacheBudget;
        long size = budget.MaxSize;
        try
        {
            await Render(editor, 0, 1);
            budget.MaxSize = editor.FrameCacheManager.Value.CalculateByteCount(0, 1) * 5 / 2;
            Task rendering = Render(editor, 0, 12);
            await Until(() => Volatile.Read(ref asked) > 1 && store.PendingBytes > 0);

            editor.GetRequiredService<IEditorClock>().Seek(Time(15));

            await rendering;
            Assert.That(GetReady(editor).Sum(static block => block.Length), Is.LessThan(12));
        }
        finally
        {
            answers.Set();
            budget.MaxSize = size;
        }
    }

    [AvaloniaTest]
    public async Task Media_that_do_not_answer_do_not_keep_the_editor_open()
    {
        (_, EditViewModel editor) = await OpenEditor();
        await Render(editor, 4, 12);
        using var answers = new ManualResetEventSlim();
        int asked = 0;
        editor.ComputeStamp = _ =>
        {
            Interlocked.Increment(ref asked);
            answers.Wait();
            return "late";
        };
        try
        {
            await Close().WaitAsync(s_timeout);
            Assert.That(Volatile.Read(ref asked), Is.EqualTo(1));
        }
        finally
        {
            answers.Set();
        }
    }

    [AvaloniaTest]
    public async Task What_memory_has_goes_to_another_folder_too()
    {
        (Project project, EditViewModel editor) = await OpenEditor();
        await Render(editor, 4, 12);
        await editor.StoreFramesAsync();
        await _store.FlushAsync();

        _folder.OnNext(NewFolder());
        await _store.FlushAsync();
        Assert.That(_store.TotalBytes, Is.Zero);

        editor = await Reopen(project);
        await Until(() => GetReady(editor).SequenceEqual([(4, 8)]));
    }

    [AvaloniaTest]
    public async Task What_only_the_disk_has_counts_and_is_deleted_by_range()
    {
        (_, EditViewModel editor) = await OpenEditor();
        await Render(editor, 4, 12);
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        cache.Clear();
        await _store.FlushAsync();

        Assert.That(cache.TotalByteCount, Is.Zero);
        Assert.That(editor.BufferStatus.CalculateCacheByteCount(4, 12), Is.Positive);

        editor.BufferStatus.DeleteCache(6, 8);
        Assert.That(GetReady(editor), Is.EqualTo(new[] { (4, 2), (8, 4) }));
    }

    [AvaloniaTest]
    public async Task Undo_and_redo_bring_back_the_frames_that_were_rendered_there()
    {
        (_, EditViewModel editor) = await OpenEditor();
        await Render(editor, 0, 12);

        await TestShell.AddElementAsync(editor, static () => new RectShape(), Time(5), Time(3), layer: 1);
        Assert.That(GetReady(editor), Is.EqualTo(new[] { (0, 5), (8, 4) }));
        await Render(editor, 0, 12);
        Assert.That(GetReady(editor), Is.EqualTo(new[] { (0, 12) }));

        int rendered = 0;
        using (RenderedFrameProbe.OnFrame(frame =>
        {
            if (frame is >= 5 and < 8) Interlocked.Increment(ref rendered);
        }))
        {
            Assert.That(await editor.UndoAsync(), Is.True);
            Assert.That(GetReady(editor), Is.EqualTo(new[] { (0, 12) }));
            using Ref<Bitmap> before = Read(editor, 6);

            Assert.That(await editor.RedoAsync(), Is.True);
            Assert.That(GetReady(editor), Is.EqualTo(new[] { (0, 12) }));
            using Ref<Bitmap> after = Read(editor, 6);
            Assert.That(Pixels(after), Is.Not.EqualTo(Pixels(before)), "Each step has a picture of its own.");
            Assert.That(rendered, Is.Zero);
        }
    }

    [AvaloniaTest]
    public async Task Undo_does_not_bring_back_what_something_beside_the_history_has_changed()
    {
        (_, EditViewModel editor) = await OpenEditor();
        await Render(editor, 0, 12);
        await TestShell.AddElementAsync(editor, static () => new RectShape(), Time(5), Time(3), layer: 1);

        editor.FrameCacheManager.Value.Invalidate();
        Assert.That(GetReady(editor), Is.Empty);
        await editor.UndoAsync();

        Assert.That(GetReady(editor), Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_range_that_memory_cannot_hold_is_ready_as_a_whole()
    {
        (_, EditViewModel editor) = await OpenEditor();
        FrameCacheBudget budget = editor.EditorService.FrameCacheBudget;
        long size = budget.MaxSize;
        try
        {
            await Render(editor, 0, 1);
            budget.MaxSize = editor.FrameCacheManager.Value.CalculateByteCount(0, 1) * 5 / 2;
            var limits = new List<MediaTime>();
            using IDisposable subscription = editor.Player.Rendering.Subscribe(status =>
            {
                if (status?.Limit is { } limit) limits.Add(limit);
            });

            await Render(editor, 0, 12);

            Assert.Multiple(() =>
            {
                Assert.That(GetReady(editor), Is.EqualTo(new[] { (0, 12) }));
                Assert.That(budget.CalculateByteCount(), Is.LessThanOrEqualTo(budget.MaxSize));
                Assert.That(limits, Is.Empty);
            });

            // With no room on the disk either it ends as before.
            _limit.OnNext(0);
            editor.FrameCacheManager.Value.RemoveAll();
            await Render(editor, 0, 12);
            Assert.That(limits, Is.EqualTo(new[] { Time(2) }));
        }
        finally
        {
            budget.MaxSize = size;
        }
    }

    [AvaloniaTest]
    public async Task A_former_size_of_the_preview_finds_its_frames_again()
    {
        (_, EditViewModel editor) = await OpenEditor();
        Config.FrameCacheScale.Value = FrameCacheConfigScale.Original;
        await Render(editor, 0, 5);

        Config.FrameCacheScale.Value = FrameCacheConfigScale.Half;
        Assert.That(GetReady(editor), Is.Empty);
        await Render(editor, 2, 4);
        Assert.That(GetReady(editor), Is.EqualTo(new[] { (2, 2) }));

        Config.FrameCacheScale.Value = FrameCacheConfigScale.Original;
        Assert.That(GetReady(editor), Is.EqualTo(new[] { (0, 5) }));
        using Ref<Bitmap> frame = Read(editor, 0);
        Assert.That(frame.Value.Width, Is.EqualTo(64));
    }

    [AvaloniaTest]
    public async Task A_different_scene_size_cannot_reuse_the_same_preview_dimensions()
    {
        (_, EditViewModel editor) = await OpenEditor();
        Config.FrameCacheScale.Value = FrameCacheConfigScale.Original;
        await TestShell.AddElementAsync(editor, static () => new RectShape { Width = { Value = 24 }, Height = { Value = 18 } },
            Time(0), Time(19), layer: 1);
        await Render(editor, 4, 8);
        await editor.StoreFramesAsync();
        await _store.FlushAsync();
        editor.Scene.FrameSize.Value = new PixelSize(128, 72);
        editor.HistoryManager.Commit();
        editor.PreviewScale.Value = RenderScale.Half;

        await AssertRedrawn(editor, 6);
    }

    [AvaloniaTest]
    public async Task Moving_and_shortening_an_element_drops_its_whole_old_range()
    {
        (_, EditViewModel editor) = await OpenEditor();
        await TestShell.AddElementAsync(editor, static () => new RectShape(), Time(5), Time(12), layer: 1);
        Element element = editor.Scene.Children.Single(e => e.ZIndex.Value == 1);
        await Render(editor, 13, 18);
        editor.GetRequiredService<IElementResizeService>().Resize(editor.Scene, [new ElementResizeRequest(element, Time(0), Time(7), 1)]);
        Assert.That(element.Range, Is.EqualTo(new TimeRange(Time(0), Time(7))));
        Assert.That(GetReady(editor), Is.EqualTo(new[] { (17, 1) }));
        await AssertRedrawn(editor, 15);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Editing_an_easing_in_place_invalidates_the_element(bool spring)
    {
        (_, EditViewModel editor) = await OpenEditor();
        Easing easing = spring ? new SpringEasing() : new SplineEasing();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 4 } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = Time(16) }, Value = { Value = 60 }, Easing = { Value = easing } });
        var rect = new RectShape();
        rect.Width.SetKeyFrameAnimation(animation);
        await TestShell.AddElementAsync(editor, () => rect, Time(0), Time(19), layer: 1);
        await Render(editor, 6, 11);
        if (easing is SpringEasing springEasing) springEasing.Damping = 40;
        else ((SplineEasing)easing).Y1 = 1;
        editor.HistoryManager.Commit();

        await AssertRedrawn(editor, 8);
    }

    private static async Task AssertRedrawn(EditViewModel editor, int frame)
    {
        Assert.That(editor.FrameCacheManager.Value.Contains(frame), Is.False);
        await Render(editor, frame - 1, frame + 2);
        using Ref<Bitmap> normal = Read(editor, frame);
        editor.BufferStatus.ClearCache();
        await Render(editor, frame - 1, frame + 2);
        using Ref<Bitmap> forced = Read(editor, frame);
        Assert.That(Pixels(normal), Is.EqualTo(Pixels(forced)));
    }

    [AvaloniaTest]
    public async Task An_edit_of_a_nested_scene_invalidates_restored_frames_before_the_first_draw([Values] bool duringLoad)
    {
        (Project project, EditViewModel editor) = await OpenEditor();
        string folder = Path.Combine(TestShell.ProjectRoot(editor), "Inner");
        Directory.CreateDirectory(folder);
        var inner = new Scene(64, 36, "Inner") { Uri = new Uri(Path.Combine(folder, "Inner.scene")), Duration = { Value = Time(20) } };
        var element = new Element { Uri = new Uri(Path.Combine(folder, "picture.layer")), Length = { Value = Time(20) } };
        element.Objects.Add(new RectShape { Width = { Value = 12 }, Height = { Value = 28 }, Fill = { Value = new SolidColorBrush(Colors.Red) } });
        inner.Children.Add(element);
        CoreSerializer.StoreToUri(inner, inner.Uri);
        using (TestShell.Editor.SuppressProjectItemActivation())
            project.Items.Add(inner);
        CoreSerializer.StoreToUri(project, project.Uri!);
        await TestShell.AddElementAsync(editor, () => new SceneDrawable { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(inner.Id.Value) } },
            Time(4), Time(14), layer: 1);
        await TestShell.WaitForAutoSavesAsync(editor);
        await Render(editor, 2, 10);
        editor.GetRequiredService<IEditorClock>().Seek(Time(0));

        string file = project.Uri!.LocalPath;
        await Close();
        await _store.FlushAsync();
        using var gate = new ManualResetEventSlim(!duringLoad);
        using var delayed = DelayStore(gate);
        try
        {
            await TestShell.Project.OpenProject(file);
            Scene[] scenes = [.. TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>()];
            inner = scenes.Single(s => s.Name.Value == "Inner");
            Scene outer = scenes.Single(s => s != inner);
            TestShell.Editor.ActivateTabItem(outer);
            editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            editor.Player.RestTime = s_timeout;
            if (!duringLoad)
            {
                await editor.StoredFramesLoaded.WaitAsync(s_timeout);
                Assert.That(GetReady(editor), Is.EqualTo(new[] { (2, 8) }));
            }

            TestShell.Editor.ActivateTabItem(inner);
            var nested = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            inner.Children.Single().Objects.OfType<RectShape>().Single().Width.Value = 54;
            gate.Set();
            await editor.StoredFramesLoaded.WaitAsync(s_timeout);
            nested.HistoryManager.Commit("resize");
            await TestShell.WaitForAutoSavesAsync(nested);
            TestShell.Editor.ActivateTabItem(outer);
            Assert.That(GetReady(editor), Is.EqualTo(new[] { (2, 2) }));
            await AssertRedrawn(editor, 8);
        }
        finally
        {
            gate.Set();
            await Close();
        }
    }

    private FrameStore DelayStore(ManualResetEventSlim gate)
    {
        var delayed = new FrameStore(_folder, _limit, _ =>
        {
            gate.Wait(s_timeout);
            return long.MaxValue;
        });
        TestShell.Editor.FrameStoreFactory = () => delayed;
        return delayed;
    }

    [AvaloniaTest]
    public async Task Clearing_while_the_store_lists_its_files_does_not_bring_back_frames_or_skips()
    {
        (Project project, EditViewModel editor) = await OpenEditor();
        await Render(editor, 4, 12);
        editor.Player.SkippedFrames.Restore(new Rational(Rate), [(5, 10)]);
        string path = project.Uri!.LocalPath;
        await Close();
        await _store.FlushAsync();
        using var gate = new ManualResetEventSlim();
        using var delayed = DelayStore(gate);
        try
        {
            editor = await TestShell.ReopenAsync(path);
            editor.Player.RestTime = s_timeout;
            await Render(editor, 0, 2);
            await Until(() => editor.BufferStatus.CacheBlocks.Value.Length > 0);
            editor.FindToolTab<TimelineTabViewModel>()!.DeleteAllFrameCache.Execute();
            await Render(editor, 12, 14);
            gate.Set();
            await editor.StoredFramesLoaded.WaitAsync(s_timeout);
            await delayed.FlushAsync();
            Assert.That(GetReady(editor), Is.EqualTo(new[] { (12, 2) }));
            Assert.That(editor.Player.SkippedFrames.IsEmpty, Is.True);
            Assert.That(delayed.TotalBytes, Is.Zero);
        }
        finally
        {
            gate.Set();
            await Close();
        }
    }

    [AvaloniaTest]
    public async Task Clearing_the_last_frames_also_clears_previously_saved_skips()
    {
        (Project project, EditViewModel editor) = await OpenEditor();
        await Render(editor, 4, 8);
        editor.Player.SkippedFrames.Restore(new Rational(Rate), [(5, 7)]);
        editor = await Reopen(project);
        await Until(() => !editor.Player.SkippedFrames.IsEmpty);
        editor.BufferStatus.ClearCache();
        await Close();
        await _store.FlushAsync();

        string state = Directory.GetFiles(_folder.Value, FrameStore.StateFileName, SearchOption.AllDirectories).Single();
        Assert.That(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(state))!["Skipped"]!.AsArray(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task The_commands_of_the_ruler_delete_them_on_the_disk_too()
    {
        (Project project, EditViewModel editor) = await OpenEditor();
        await Render(editor, 0, 12);
        editor.FrameCacheManager.Value.Clear();
        Assert.That(GetReady(editor), Is.EqualTo(new[] { (0, 12) }), "Giving the memory back leaves them on the disk.");
        editor.Player.SkippedFrames.Restore(new Rational(Rate), [(0, 10)]);

        editor.BufferStatus.DeleteCache(3, 6);
        Assert.That(GetReady(editor), Is.EqualTo(new[] { (0, 3), (6, 6) }));

        editor.BufferStatus.ClearCache();
        Assert.Multiple(() =>
        {
            Assert.That(GetReady(editor), Is.Empty);
            Assert.That(editor.Player.SkippedFrames.IsEmpty, Is.True, "Otherwise they come back by themselves.");
        });
        editor = await Reopen(project);
        await _store.FlushAsync();
        Assert.That(GetReady(editor), Is.Empty);
    }

    private static void WritePicture(string path, int width)
    {
        using var bitmap = new SKBitmap(width, 36);
        bitmap.Erase(SKColors.Red);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }

    private static string NewFolder() => Path.Combine(TestShell.NewWorkspace("stored-frames"), Guid.NewGuid().ToString("N"));

    private static (int Start, int Length)[] GetReady(EditViewModel editor)
        => [.. editor.FrameCacheManager.Value.CalculateBlocks().Select(static block => (block.Start, block.Length))];

    private static Ref<Bitmap> Read(EditViewModel editor, int frame)
    {
        Assert.That(editor.FrameCacheManager.Value.TryGet(frame, out Ref<Bitmap>? bitmap), Is.True);
        return bitmap!;
    }

    private static byte[] Pixels(Ref<Bitmap> bitmap) => bitmap.Value.GetPixelSpan().ToArray();

    private static async Task Render(EditViewModel editor, int start, int end)
    {
        editor.FindToolTab<TimelineTabViewModel>()!.FrameSelection.Value = new FrameSelectionRange(Time(start), Time(end));
        await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);
    }

    private static async Task Close()
    {
        await TestReset.ResetShellAsync();
    }

    private async Task<EditViewModel> Reopen(Project project)
    {
        string path = project.Uri!.LocalPath;
        await Close();
        await _store.FlushAsync();
        EditViewModel editor = await TestShell.ReopenAsync(path);
        editor.Player.RestTime = s_timeout;
        return editor;
    }

    private static MediaTime Time(int frame) => MediaTime.FromFrames(frame, new Rational(Rate));

    private static Task Until(Func<bool> condition) => HeadlessTestHelpers.WaitUntilAsync(condition, s_timeout, pump: false);

    // With an element that tells which frames are rendered.
    private static async Task<(Project Project, EditViewModel Editor)> OpenEditor()
    {
        TestGpu.RequireAnyDevice();
        (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("stored-frames", 64, 36,
            frameRate: Rate, sampleRate: 48000, duration: Time(20));
        RenderThreadDrain.Drain(s_timeout);
        editor.Player.RestTime = s_timeout;
        await RenderAndPlayTests.AddProbe(editor, 20);
        await TestShell.WaitForAutoSavesAsync(editor);
        return (project, editor);
    }
}
