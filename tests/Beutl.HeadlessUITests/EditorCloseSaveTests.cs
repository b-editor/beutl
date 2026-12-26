using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.HistoryTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

public class EditorCloseSaveTests
{
    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Closing_only_replaces_changed_element_files(bool closeProject, bool editElement)
    {
        EditViewModel editor = await OpenEditorAsync();
        Uri sceneUri = editor.Scene.Uri!;
        Element[] elements = Enumerable
            .Range(0, 100)
            .Select(i => new Element
            {
                Uri = new Uri(Path.Combine(Path.GetDirectoryName(sceneUri.LocalPath)!, $"clip-{i}.belm")),
                Name = { Value = $"Clip {i}" },
            })
            .ToArray();
        bool suppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = true;
            editor.Scene.Children.AddRange(elements);
            editor.HistoryManager.Commit();
            Assert.That(await editor.SaveAsync(), Is.True);
            if (editElement)
                elements[50].Name.Value = "Edited before closing";

            var replaced = new System.Collections.Concurrent.ConcurrentBag<string>();
            using (
                StorageWriteTransaction.InjectFaultsForTesting(
                    (step, path) =>
                    {
                        if (step == StorageWriteStep.Replace && Path.GetExtension(path) == ".belm")
                            replaced.Add(path);
                    }
                )
            )
            {
                if (closeProject)
                    await TestShell.Project.CloseProjectAsync();
                else
                    await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!);
            }

            Assert.That(replaced, Is.EquivalentTo(editElement ? new[] { elements[50].Uri!.LocalPath } : []));
            Scene restored = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
            Assert.That(restored.Children.Count, Is.EqualTo(elements.Length));
            Assert.That(
                restored.Children.Single(e => e.Id.Value == elements[50].Id.Value).Name.Value,
                Is.EqualTo(editElement ? "Edited before closing" : "Clip 50")
            );
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = suppressed;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_direct_save_holds_the_project_writer_while_auto_save_is_queued()
    {
        EditViewModel editor = await OpenEditorAsync();
        string elementPath = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "clip.belm");
        bool suppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        bool autoSaveStarted = false;
        var autoSaveCompleted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var replacingElement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var autoSave = (AutoSaveService)editor.GetService(typeof(AutoSaveService))!;
        using IDisposable subscription = autoSave.SaveProgress.Subscribe(progress =>
        {
            autoSaveStarted = true;
            if (progress.Percentage == 100)
                autoSaveCompleted.TrySetResult(progress.Error);
        });
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting(
            (step, path) =>
            {
                if (step != StorageWriteStep.Replace || path != elementPath || !replacingElement.TrySetResult())
                    return;
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException();
            }
        );

        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = true;
            editor.Scene.Children.Add(new Element { Uri = new Uri(elementPath) });
            Task<bool> save = editor.SaveAsync().AsTask();
            bool writerWasHeld;
            bool autoSaveStartedDuringSave;
            try
            {
                await replacingElement.Task.WaitAsync(TimeSpan.FromSeconds(10));
                using (IDisposable? competingWrite = TestShell.Editor.ActiveWorkspace.Value.TryBeginProjectFileWrite())
                    writerWasHeld = competingWrite is null;

                EditViewModel.IsAutoSaveSuppressedForTesting = false;
                editor.Scene.Duration.Value = MediaTime.FromSeconds(73);
                editor.HistoryManager.Commit();
                HeadlessTestHelpers.Settle();
                autoSaveStartedDuringSave = autoSaveStarted;
            }
            finally
            {
                release.Set();
            }

            Assert.That(await save.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(await autoSaveCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.Null);
            Assert.Multiple(() =>
            {
                Assert.That(writerWasHeld, Is.True);
                Assert.That(autoSaveStartedDuringSave, Is.False);
            });
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = suppressed;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Auto_save_keeps_the_UI_responsive_and_explicit_save_waits_for_older_writes()
    {
        EditViewModel editor = await OpenEditorAsync();
        Uri uri = editor.Scene.Uri!;
        bool suppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        using var faults = StorageWriteTransaction.InjectFaultsForTesting(
            (step, path) =>
            {
                if (step != StorageWriteStep.Replace || path != uri.LocalPath || Interlocked.Increment(ref writes) != 1)
                    return;
                started.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException();
            }
        );
        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = false;
            editor.Scene.Duration.Value = MediaTime.FromSeconds(71);
            editor.HistoryManager.Commit("First edit");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(Avalonia.Threading.Dispatcher.UIThread.CheckAccess(), Is.True);

            editor.Scene.Duration.Value = MediaTime.FromSeconds(72);
            editor.HistoryManager.Commit("Edit while saving");
            Task<bool> explicitSave = editor.SaveAsync().AsTask();
            Assert.That(explicitSave.IsCompleted, Is.False);
            bool dispatched = false;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => dispatched = true);
            Assert.That(dispatched, Is.True);
            HeadlessTestHelpers.Render();

            release.Set();
            Assert.That(await explicitSave.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!);
            Assert.That(
                CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value,
                Is.EqualTo(MediaTime.FromSeconds(72))
            );
        }
        finally
        {
            release.Set();
            EditViewModel.IsAutoSaveSuppressedForTesting = suppressed;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Blocked_history_jump_pauses_before_flushing_pending_nudge(bool useEntry)
    {
        EditViewModel editor = await OpenEditorAsync();
        try
        {
            var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
            await adder.AddAsync(
                [
                    new ElementDescription(
                        Start: MediaTime.FromSeconds(1),
                        Length: MediaTime.FromSeconds(3),
                        Layer: 0,
                        Source: new ElementSource.EngineObject(() => new RectShape())
                    ),
                ],
                CancellationToken.None
            );
            HeadlessTestHelpers.Settle();
            Element element = editor.Scene.Children.Single();
            MediaTime originalStart = element.Start.Value;
            editor.HistoryManager.Record(() => { }, () => throw new IOException("Injected undo failure."));
            editor.HistoryManager.Commit("Failing operation");
            Assert.Throws<HistoryReplayException>(() => editor.HistoryManager.Undo());
            HistoryEntry blockedEntry = editor.HistoryManager.Entries[0];
            int boundary = editor.HistoryManager.CurrentIndex;
            var nudge = (IElementNudgeService)editor.GetService(typeof(IElementNudgeService))!;
            var playbackDuringFlush = new List<bool>();
            using var subscription = editor.HistoryManager.StateChanged.Subscribe(_ =>
                playbackDuringFlush.Add(editor.Player.IsPlaying.Value)
            );

            nudge.Nudge(editor.Scene, [element], 1);
            MediaTime nudgedStart = element.Start.Value;
            Assert.That(editor.HistoryManager.HasPendingOperations, Is.True);
            editor.Player.IsPlaying.Value = true;

            bool moved = useEntry
                ? await editor.JumpToHistoryAsync(blockedEntry, CancellationToken.None)
                : await editor.JumpToHistoryAsync(0);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(moved, Is.False);
                Assert.That(
                    playbackDuringFlush,
                    Is.EqualTo(new[] { false }),
                    "Pending work must commit only after playback pauses."
                );
                Assert.That(editor.Player.IsPlaying.Value, Is.False);
                Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
                Assert.That(editor.HistoryManager.CurrentIndex, Is.EqualTo(boundary + 1));
                Assert.That(element.Start.Value, Is.EqualTo(nudgedStart));
            }

            Assert.That(await editor.UndoAsync(), Is.True);
            Assert.That(element.Start.Value, Is.EqualTo(originalStart));
            Assert.That(await editor.UndoAsync(), Is.False);
        }
        finally
        {
            await editor.Player.Pause();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false, false, "en")]
    [TestCase(false, true, "ja")]
    [TestCase(true, false, "ja")]
    [TestCase(true, true, "en")]
    public async Task Failed_history_replay_allows_new_edits_auto_save_and_close(
        bool redo,
        bool closeProject,
        string culture
    )
    {
        EditViewModel editor = await OpenEditorAsync();
        EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
        Uri uri = editor.Scene.Uri!;
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            using var notifications = new NotificationCapture(TestShell.Notifications);
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            using var history = new HistoryViewModel(editor);
            editor.Scene.Duration.Value = MediaTime.FromSeconds(10);
            editor.HistoryManager.Commit("Earlier edit");
            editor.HistoryManager.Record(
                () =>
                {
                    editor.Scene.Duration.Value = MediaTime.FromSeconds(13);
                    if (redo)
                        throw new IOException("Injected redo failure.");
                },
                () =>
                {
                    editor.Scene.Duration.Value = MediaTime.FromSeconds(12);
                    if (!redo)
                        throw new IOException("Injected undo failure.");
                }
            );
            editor.HistoryManager.Commit("Failing operation");
            if (redo)
                Assert.That(await editor.UndoAsync(), Is.True);
            HistoryEntry[] entries = editor.HistoryManager.GetEntriesSnapshot();
            int boundary = editor.HistoryManager.CurrentIndex;

            Assert.That(redo ? await editor.RedoAsync() : await editor.UndoAsync(), Is.False);
            HeadlessTestHelpers.Settle();
            Assert.That(editor.HistoryManager.Entries, Is.EqualTo(entries));
            Assert.That(history.Entries, Is.EqualTo(entries));
            Assert.That(history.CurrentIndex.Value, Is.EqualTo(boundary));
            Assert.That(await editor.UndoAsync(), Is.False);
            Assert.That(await editor.RedoAsync(), Is.False);
            Assert.That(await editor.JumpToHistoryAsync(0), Is.False);
            Notification notification = notifications.Single();
            Assert.That(notification.Message, Is.EqualTo(Strings.History_RestrictedAfterFailure));
            Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));

            int stateChanges = 0;
            using var subscription = editor.HistoryManager.StateChanged.Subscribe(_ => stateChanges++);
            MediaTime survivingDuration = editor.Scene.Duration.Value;
            editor.Scene.Duration.Value = MediaTime.FromSeconds(73);
            Assert.DoesNotThrow(() => editor.HistoryManager.Commit("Edit after failed replay"));
            Assert.That(stateChanges, Is.EqualTo(1));
            Assert.That(history.Entries.Take(boundary + 1), Is.EqualTo(entries.Take(boundary + 1)));
            Assert.That(await editor.JumpToHistoryAsync(0), Is.False);
            Assert.That(editor.Scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
            Assert.That(await editor.UndoAsync(), Is.True);
            Assert.That(editor.Scene.Duration.Value, Is.EqualTo(survivingDuration));
            Assert.That(await editor.UndoAsync(), Is.False);
            Assert.That(await editor.RedoAsync(), Is.True);
            Assert.That(editor.Scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));

            // Check the actual auto-saved document before the close path can save it again. The edit, its undo and
            // its redo each queue an auto-save; the first already writes 73 s, so reading until the file holds it
            // can observe the undo's 13 s in between. Wait for every queued auto-save, then read once.
            await TestShell.WaitForAutoSavesAsync(editor);
            Assert.That(
                CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value,
                Is.EqualTo(editor.Scene.Duration.Value)
            );

            if (closeProject)
                await TestShell.Project.CloseProjectAsync();
            else
                await TestShell.Editor.CloseTabItem(tab);

            Assert.That(TestShell.Editor.TabItems, Does.Not.Contain(tab));
            Assert.That(
                CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value,
                Is.EqualTo(MediaTime.FromSeconds(73))
            );
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Closing_waits_for_a_pending_media_hash_and_persists_it(bool closeProject)
    {
        EditViewModel editor = await OpenEditorAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string media = Path.Combine(BeutlHomeIsolation.CurrentHome!, "close-media.png");
        File.WriteAllBytes(
            media,
            Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
            )
        );
        Uri sceneUri = editor.Scene.Uri!;
        using (editor.HistoryManager.SuppressRecording())
        {
            var source = new Beutl.Media.Source.ImageSource();
            source.ReadFrom(new Uri(media));
            var element = new Element
            {
                Uri = new Uri(Path.Combine(Path.GetDirectoryName(sceneUri.LocalPath)!, "media.belm")),
            };
            element.Objects.Add(new Beutl.Graphics.SourceImage { Source = { Value = source } });
            editor.Scene.Children.Add(element);
        }
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        editor.CaptureMediaFingerprints = async (scene, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            await new Beutl.Editor.MissingMediaService(
                TestShell.FontManager,
                TestShell.Decoders
            ).UpdateFingerprintsAsync(scene, token);
        };
        try
        {
            editor.ScheduleMediaFingerprints();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task close = closeProject
                ? TestShell.Project.CloseProjectAsync()
                : TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!).AsTask();
            Assert.That(close.IsCompleted, Is.False);
            release.SetResult();
            await close.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(
                CoreSerializer
                    .RestoreFromUri<Scene>(sceneUri)
                    .MediaFingerprints.ContainsKey(new Uri(media).AbsoluteUri),
                Is.True
            );
        }
        finally
        {
            release.TrySetResult();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Closing_flushes_a_pending_nudge(bool closeProject)
    {
        EditViewModel editor = await OpenEditorAsync();
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await adder.AddAsync(
            [
                new ElementDescription(
                    Start: MediaTime.FromSeconds(1),
                    Length: MediaTime.FromSeconds(3),
                    Layer: 0,
                    Source: new ElementSource.EngineObject(() => new RectShape())
                ),
            ],
            CancellationToken.None
        );
        HeadlessTestHelpers.Settle();
        await editor.SaveAsync();
        Element element = editor.Scene.Children.Single();
        Uri uri = element.Uri!;
        var nudge = (IElementNudgeService)editor.GetService(typeof(IElementNudgeService))!;

        nudge.Nudge(editor.Scene, [element], 1);
        MediaTime expected = element.Start.Value;
        if (closeProject)
            await TestShell.Project.CloseProjectAsync();
        else
            await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!);
        HeadlessTestHelpers.Settle();

        // The file keeps the start to a tick, which reads back onto the same frame.
        Assert.That(
            CoreSerializer
                .RestoreFromUri<Element>(uri)
                .Start.Value.RoundToFrame(new Rational(30), MidpointRounding.AwayFromZero),
            Is.EqualTo(expected)
        );
    }

    [AvaloniaTest]
    public async Task Closing_waits_for_the_file_writer_and_persists_queued_edits()
    {
        EditViewModel editor = await OpenEditorAsync();
        Uri uri = editor.Scene.Uri!;
        EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
        IDisposable writer = await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None);
        Task close;
        try
        {
            editor.Scene.Duration.Value = MediaTime.FromSeconds(73);
            editor.HistoryManager.Commit();
            HeadlessTestHelpers.Settle();
            close = TestShell.Editor.CloseTabItem(tab).AsTask();
            Assert.That(close.IsCompleted, Is.False);
        }
        finally
        {
            writer.Dispose();
        }

        await close.WaitAsync(TimeSpan.FromSeconds(10));
        HeadlessTestHelpers.Settle();
        Assert.That(CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_failed_close_save_keeps_the_editor_available_for_retry(bool closeProject)
    {
        EditViewModel editor = await OpenEditorAsync();
        EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
        Uri uri = editor.Scene.Uri!;
        editor.Scene.Duration.Value = MediaTime.FromSeconds(73);

        using (
            StorageWriteTransaction.InjectFaultsForTesting(
                (step, path) =>
                {
                    if (step == StorageWriteStep.Replace && path == uri.LocalPath)
                        throw new IOException("Injected close save failure.");
                }
            )
        )
        {
            if (closeProject)
            {
                Assert.That(
                    await TestShell.Project.TryCloseProjectAsync(
                        TestShell.Project.CurrentProject.Value!,
                        ProjectService.ProjectCloseIntent.SaveChanges
                    ),
                    Is.False
                );
            }
            else
            {
                await TestShell.Editor.CloseTabItem(tab);
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Editor.TabItems, Does.Contain(tab));
            Assert.That(tab.Context.Value, Is.SameAs(editor));
            Assert.That(editor.IsDisposingOrDisposed, Is.False);
            Assert.That(editor.IsEnabled.Value, Is.True);
            Assert.That(editor.Scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
        });
        await TestShell.Editor.CloseTabItem(tab);
        Assert.That(CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
    }

    [AvaloniaTest]
    public async Task An_explicit_discard_does_not_persist_pending_edits()
    {
        EditViewModel editor = await OpenEditorAsync();
        Uri uri = editor.Scene.Uri!;
        MediaTime original = editor.Scene.Duration.Value;
        editor.Scene.Duration.Value = MediaTime.FromSeconds(73);

        Assert.That(
            await TestShell.Project.TryCloseProjectAsync(
                TestShell.Project.CurrentProject.Value!,
                ProjectService.ProjectCloseIntent.DiscardChanges
            ),
            Is.True
        );

        Assert.That(CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value, Is.EqualTo(original));
    }

    [AvaloniaTest]
    public async Task Overlapping_tab_closes_do_not_dispose_the_context_twice()
    {
        EditViewModel editor = await OpenEditorAsync();
        EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
        Uri uri = editor.Scene.Uri!;
        editor.Scene.Duration.Value = MediaTime.FromSeconds(73);
        IDisposable writer = await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None);
        Task first;
        Task second;
        try
        {
            first = TestShell.Editor.CloseTabItem(tab).AsTask();
            second = TestShell.Editor.CloseTabItem(tab).AsTask();
        }
        finally
        {
            writer.Dispose();
        }

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(TestShell.Editor.TabItems, Does.Not.Contain(tab));
        Assert.That(CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
    }

    [AvaloniaTest]
    public async Task Window_close_is_refused_when_a_standalone_scene_cannot_save()
    {
        await TestReset.ResetShellAsync();
        string directory = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            "standalone-close-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        var scene = new Scene { Uri = new Uri(Path.Combine(directory, "main.scene")) };
        CoreSerializer.StoreToUri(scene, scene.Uri);
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
        scene.Duration.Value = MediaTime.FromSeconds(73);

        using (
            StorageWriteTransaction.InjectFaultsForTesting(
                (step, path) =>
                {
                    if (step == StorageWriteStep.Replace && path == scene.Uri.LocalPath)
                        throw new IOException("Injected standalone close failure.");
                }
            )
        )
        {
            Assert.That(await TestShell.MainViewModel.TryDisposeForWindowCloseAsync(), Is.False);
        }

        Assert.That(TestShell.Editor.TabItems, Does.Contain(tab));
        Assert.That(((EditViewModel)tab.Context.Value).IsDisposingOrDisposed, Is.False);
        await TestShell.Editor.CloseTabItem(tab);
    }

    [AvaloniaTest]
    public async Task Worktree_transition_teardown_does_not_write_the_old_scene()
    {
        EditViewModel editor = await OpenEditorAsync();
        Uri uri = editor.Scene.Uri!;
        MediaTime original = editor.Scene.Duration.Value;
        editor.Scene.Duration.Value = MediaTime.FromSeconds(73);

        using (IDisposable? mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation())
        {
            Assert.That(mutation, Is.Not.Null);
            await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!);
        }

        Assert.That(CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value, Is.EqualTo(original));
    }

    [AvaloniaTest]
    public async Task Failed_auto_save_skips_view_state_write_and_coalesces_error_notifications()
    {
        EditViewModel editor = await OpenEditorAsync();
        Uri sceneUri = editor.Scene.Uri!;
        string sceneDir = Path.GetDirectoryName(sceneUri.LocalPath)!;
        Element[] elements =
        [
            new Element { Uri = new Uri(Path.Combine(sceneDir, "fail-1.belm")), Name = { Value = "One" } },
            new Element { Uri = new Uri(Path.Combine(sceneDir, "fail-2.belm")), Name = { Value = "Two" } },
        ];
        bool suppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = true;
            editor.Scene.Children.AddRange(elements);
            editor.HistoryManager.Commit();
            Assert.That(await editor.SaveAsync(), Is.True);

            string viewStateDir = EditorConstants.GetViewStateDirectory(sceneUri);
            if (Directory.Exists(viewStateDir))
                Directory.Delete(viewStateDir, recursive: true);

            var autoSave = (AutoSaveService)editor.GetService(typeof(AutoSaveService))!;
            var autoSaveFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using IDisposable sub = autoSave.SaveProgress.Subscribe(progress =>
            {
                if (progress.Percentage == 100)
                    autoSaveFinished.TrySetResult();
            });

            using var notifications = new NotificationCapture(TestShell.Notifications);
            using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting(
                (step, path) =>
                {
                    if (step == StorageWriteStep.Replace && Path.GetExtension(path) == ".belm")
                        throw new IOException("Simulated disk write failure");
                }
            );

            EditViewModel.IsAutoSaveSuppressedForTesting = false;
            elements[0].Name.Value = "One edited";
            elements[1].Name.Value = "Two edited";
            editor.HistoryManager.Commit();

            await autoSaveFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();

            int errorToasts = notifications.All.Count(item =>
                item.Type == NotificationType.Error && item.Message == MessageStrings.FileSaveException
            );
            Assert.Multiple(() =>
            {
                Assert.That(
                    Directory.Exists(viewStateDir),
                    Is.False,
                    "View state should not be written when auto-save already failed."
                );
                Assert.That(
                    errorToasts,
                    Is.EqualTo(1),
                    "Multiple file failures in one auto-save batch should emit a single error notification."
                );
            });
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = suppressed;
            await TestReset.ResetShellAsync();
        }
    }

    [Test]
    public void EditorHost_previous_operation_failure_filter_ignores_expected_close_abort_and_cancellation()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                EditorHostViewModel.ShouldLogPreviousOperationFailure(new ProjectCloseAbortedException("aborted")),
                Is.False
            );
            Assert.That(
                EditorHostViewModel.ShouldLogPreviousOperationFailure(new OperationCanceledException()),
                Is.False
            );
            Assert.That(
                EditorHostViewModel.ShouldLogPreviousOperationFailure(new InvalidOperationException("unexpected")),
                Is.True
            );
        });
    }

    private static async Task<EditViewModel> OpenEditorAsync()
    {
        await TestReset.ResetShellAsync();
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        bool enable = config.EnableForNewProjects.Value;
        try
        {
            config.EnableForNewProjects.Value = false;
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(
                "close-save-" + Guid.NewGuid().ToString("N"),
                320,
                180
            );
            await editor.SaveAsync();
            return editor;
        }
        finally
        {
            config.EnableForNewProjects.Value = enable;
        }
    }
}
