using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

/// <summary>
/// File Browser writes go through the workspace admission of the host that owns the tab's editor
/// context, whichever extension authored that context, so none of them can land while Git replaces
/// the worktree.
/// </summary>
[TestFixture]
public sealed class FileBrowserWriteAdmissionTests
{
    private const int PluginPackageId = 232_600;

    [AvaloniaTest]
    public async Task Built_in_editor_context_writes_wait_out_a_worktree_mutation()
    {
        EditViewModel editor = await OpenSceneWithoutPendingWritesAsync("filebrowser-admission-builtin");
        using var browser = new FileBrowserTabViewModel(editor);

        await AssertWritesFollowWorkspaceReservation(browser, TestShell.ProjectRoot(editor), coversResources: true);
    }

    [AvaloniaTest]
    public async Task Plugin_provided_editor_context_writes_wait_out_a_worktree_mutation()
    {
        EditViewModel editor = await OpenSceneWithoutPendingWritesAsync("filebrowser-admission-plugin");
        using PluginEditorTab tab = await PluginEditorTab.OpenAsync(TestShell.ProjectRoot(editor));
        using var browser = new FileBrowserTabViewModel(tab.Context);

        // The context the plugin authored serves no admission of its own; the host that opened it does.
        Assert.That(tab.Context.GetService(typeof(IProjectFileWriteAdmission)), Is.Null);
        await AssertWritesFollowWorkspaceReservation(browser, TestShell.ProjectRoot(editor), coversResources: false);
    }

    [AvaloniaTest]
    public async Task A_context_no_host_owns_is_refused()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-admission-unowned", 320, 180)).Editor;
        using var context = new PluginEditorContext(new PluginDocument());
        using var browser = new FileBrowserTabViewModel(context);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await browser.TransferFilesToDirectoryAsync([(fixture.CopySource, false)], fixture.TargetDir, move: false);
        await browser.TransferFilesToDirectoryAsync([(fixture.MoveSource, false)], fixture.TargetDir, move: true);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "copy.txt")), Is.False);
            Assert.That(File.Exists(fixture.MoveSource), Is.True);
            Assert.That(
                notifications.All.Select(n => n.Type),
                Is.EqualTo(new[] { NotificationType.Error, NotificationType.Error }),
                "an unowned context is a wiring fault, not permission"
            );
        });
    }

    [AvaloniaTest]
    public async Task A_second_host_does_not_admit_the_first_hosts_tabs()
    {
        EditViewModel editor = (
            await TestShell.OpenNewSceneAsync("filebrowser-admission-second-host", 320, 180)
        ).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var secondHost = new EditorService(
            TestShell.Extensions,
            TestShell.MainViewModel.AppServices,
            TestShell.Sessions
        );

        // The second host is free; the first, which owns the editor, is mid-mutation.
        using (IDisposable? mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation())
        {
            Assert.That(mutation, Is.Not.Null);
            Assert.That(secondHost.ActiveWorkspace.Value.TryBeginWorktreeMutation(), Is.Not.Null);
            await browser.TransferFilesToDirectoryAsync([(fixture.CopySource, false)], fixture.TargetDir, move: false);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "copy.txt")), Is.False);
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.FileBrowser_WorkspaceBusy) })
            );
        });
    }

    [AvaloniaTest]
    public async Task Single_delete_confirmed_during_a_worktree_mutation_is_refused()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-admission-delete", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var item = new FileSystemItemViewModel(TestShell.Thumbnails, fixture.CopySource, isDirectory: false);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        // The mutation starts while the confirmation is open, and the user confirms into it.
        using (var confirmation = new ConfirmationDuringMutation(browser))
        {
            await browser.DeleteItemAsync(item);
            Assert.That(confirmation.Confirmed, Is.True, "the dialog must have been confirmed");
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(fixture.CopySource), Is.True, "delete");
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.FileBrowser_WorkspaceBusy) })
            );
        });

        browser.ConfirmAsync = static _ => Task.FromResult(FAContentDialogResult.Primary);
        await browser.DeleteItemAsync(item);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(fixture.CopySource), Is.False, "delete on a free workspace");
            Assert.That(notifications.All, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Multi_delete_confirmed_during_a_worktree_mutation_is_refused()
    {
        EditViewModel editor = (
            await TestShell.OpenNewSceneAsync("filebrowser-admission-multi-delete", 320, 180)
        ).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var first = new FileSystemItemViewModel(TestShell.Thumbnails, fixture.CopySource, isDirectory: false);
        using var second = new FileSystemItemViewModel(TestShell.Thumbnails, fixture.MoveSource, isDirectory: false);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        using (var confirmation = new ConfirmationDuringMutation(browser))
        {
            await browser.DeleteItemsAsync([first, second]);
            Assert.That(confirmation.Confirmed, Is.True, "the dialog must have been confirmed");
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(fixture.CopySource), Is.True, "first");
            Assert.That(File.Exists(fixture.MoveSource), Is.True, "second");
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.FileBrowser_WorkspaceBusy) }),
                "one refusal covers the whole batch"
            );
        });

        browser.ConfirmAsync = static _ => Task.FromResult(FAContentDialogResult.Primary);
        await browser.DeleteItemsAsync([first, second]);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(fixture.CopySource), Is.False, "first on a free workspace");
            Assert.That(File.Exists(fixture.MoveSource), Is.False, "second on a free workspace");
            Assert.That(notifications.All, Has.Count.EqualTo(1));
        });
    }

    // Copying footage from an external drive can take minutes. The copy runs off the UI thread, so the
    // editor keeps responding, and keeps the project files reserved until it ends, so no worktree
    // mutation lands on files it is still writing.
    [AvaloniaTest]
    public async Task Copy_runs_off_the_UI_thread_and_keeps_the_project_files_reserved_until_it_ends()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-background-copy", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var copyStarted = new ManualResetEventSlim();
        using var releaseCopy = new ManualResetEventSlim();
        browser.CopyFile = (source, destination) =>
        {
            copyStarted.Set();
            releaseCopy.Wait(TimeSpan.FromSeconds(30));
            File.Copy(source, destination);
        };

        Task copy = browser.TransferFilesToDirectoryAsync(
            [(fixture.CopySource, false)],
            fixture.TargetDir,
            move: false
        );
        try
        {
            Assert.That(copyStarted.Wait(TimeSpan.FromSeconds(30)), Is.True, "the copy must start");
            bool dispatched = false;
            await Dispatcher.UIThread.InvokeAsync(() => dispatched = true, DispatcherPriority.Background);
            using IProjectFileWriteLease? writeDuringCopy =
                TestShell.Editor.ActiveWorkspace.Value.TryBeginProjectFileWrite();

            Assert.Multiple(() =>
            {
                Assert.That(dispatched, Is.True);
                Assert.That(copy.IsCompleted, Is.False, "the UI thread must run other work while the copy runs");
                Assert.That(writeDuringCopy, Is.Null, "the copy keeps the project files reserved");
            });
        }
        finally
        {
            releaseCopy.Set();
            await ObserveAsync(copy);
        }

        // Writers that waited for the copy, such as the editor's media fingerprint update, go first.
        using IProjectFileWriteLease writeAfterCopy = await TestShell
            .Editor.BeginProjectFileWriteAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Multiple(() =>
        {
            Assert.That(copy.IsCompletedSuccessfully, Is.True);
            Assert.That(File.ReadAllText(Path.Combine(fixture.TargetDir, "copy.txt")), Is.EqualTo("copy"));
        });
    }

    // A transfer that runs for a while shows a notification, and its Cancel stops the transfer before
    // the next entry. The file being copied when the user cancels is finished.
    [AvaloniaTest]
    public async Task A_long_copy_is_canceled_from_its_notification()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-cancel-copy", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using var copyStarted = new ManualResetEventSlim();
        using var releaseCopy = new ManualResetEventSlim();
        int copies = 0;
        browser.TransferNotificationDelay = TimeSpan.Zero;
        browser.CopyFile = (source, destination) =>
        {
            Interlocked.Increment(ref copies);
            copyStarted.Set();
            releaseCopy.Wait(TimeSpan.FromSeconds(30));
            File.Copy(source, destination);
        };

        Task copy = browser.TransferFilesToDirectoryAsync(
            [(fixture.CopySource, false), (fixture.MoveSource, false)],
            fixture.TargetDir,
            move: false
        );
        Notification? running = null;
        try
        {
            Assert.That(copyStarted.Wait(TimeSpan.FromSeconds(30)), Is.True, "the copy must start");
            await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty, TimeSpan.FromSeconds(30));
            Notification shown = notifications.All.Single();
            running = shown;
            Assert.Multiple(() =>
            {
                Assert.That(shown.Type, Is.EqualTo(NotificationType.Information));
                Assert.That(shown.Message, Is.EqualTo(Strings.FileBrowser_CopyingFiles));
                Assert.That(shown.Actions?.Select(action => action.Text), Is.EqualTo(new[] { Strings.Cancel }));
                Assert.That(
                    shown.Actions?.Single().DismissOnInvoke,
                    Is.False,
                    "the notification stays until the file being copied is done"
                );
            });
            shown.Actions![0].Callback();
        }
        finally
        {
            releaseCopy.Set();
            await ObserveAsync(copy);
        }

        using IProjectFileWriteLease writeAfterCopy = await TestShell
            .Editor.BeginProjectFileWriteAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Multiple(() =>
        {
            Assert.That(copy.IsCompletedSuccessfully, Is.True);
            Assert.That(Volatile.Read(ref copies), Is.EqualTo(1), "nothing is copied after Cancel");
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "copy.txt")), Is.True);
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "move.txt")), Is.False);
            Assert.That(running?.CancellationToken.IsCancellationRequested, Is.True, "the notification is dismissed");
            Assert.That(notifications.All, Has.Count.EqualTo(1), "a canceled copy is no failure");
        });
    }

    // Cancel stops a folder copy before its next file, and the files already copied stay, as they do
    // when a drop of several files is canceled. Dropping the folder again and merging completes it.
    [AvaloniaTest]
    public async Task A_folder_copy_canceled_partway_keeps_what_it_copied_and_merging_completes_it()
    {
        EditViewModel editor = await OpenSceneWithoutPendingWritesAsync("filebrowser-cancel-folder-copy");
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        string folder = Directory.CreateDirectory(Path.Combine(fixture.SourceDir, "footage")).FullName;
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "b");
        string copiedFolder = Path.Combine(fixture.TargetDir, "footage");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using var copyStarted = new ManualResetEventSlim();
        using var releaseCopy = new ManualResetEventSlim();
        int copies = 0;
        browser.TransferNotificationDelay = TimeSpan.Zero;
        browser.CopyFile = (source, destination) =>
        {
            Interlocked.Increment(ref copies);
            copyStarted.Set();
            releaseCopy.Wait(TimeSpan.FromSeconds(30));
            File.Copy(source, destination);
        };

        Task copy = browser.TransferFilesToDirectoryAsync([(folder, true)], fixture.TargetDir, move: false);
        try
        {
            Assert.That(copyStarted.Wait(TimeSpan.FromSeconds(30)), Is.True, "the copy must start");
            await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty, TimeSpan.FromSeconds(30));
            notifications.All.Single().Actions![0].Callback();
        }
        finally
        {
            releaseCopy.Set();
            await ObserveAsync(copy);
        }

        Assert.Multiple(() =>
        {
            Assert.That(copy.IsCompletedSuccessfully, Is.True);
            Assert.That(Volatile.Read(ref copies), Is.EqualTo(1), "nothing is copied after Cancel");
            Assert.That(Directory.GetFiles(copiedFolder), Has.Length.EqualTo(1), "the copied file stays");
            Assert.That(notifications.All, Has.Count.EqualTo(1), "a canceled copy is no failure");
        });

        browser.TransferNotificationDelay = Timeout.InfiniteTimeSpan;
        browser.CopyFile = static (source, destination) => File.Copy(source, destination);
        browser.ConfirmAsync = static _ => Task.FromResult(FAContentDialogResult.Primary);
        await browser
            .TransferFilesToDirectoryAsync([(folder, true)], fixture.TargetDir, move: false)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That(
                Directory.GetFiles(copiedFolder).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "a.txt", "b.txt" }),
                "merging copies what is missing"
            );
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Title, n.Message)),
                Is.EqualTo(new[] { (NotificationType.Information, Strings.Copy, Strings.FileBrowser_CopyingFiles) }),
                "the second drop is no failure"
            );
        });
    }

    // The directory watcher can list a file while it is still being copied, with the size written so
    // far, and it keeps that item when only a project, scene or element file changed. Once the
    // transfer ends, the transferred items read their details again; the rest of the listing and the
    // selection stay.
    [AvaloniaTest]
    public async Task A_file_listed_while_it_was_copied_shows_its_finished_size_once_the_copy_ends()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-copy-listing", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        string source = Path.Combine(fixture.SourceDir, "main.scene");
        File.WriteAllText(source, "scene");
        string copied = Path.Combine(fixture.TargetDir, "main.scene");
        browser.RootPath.Value = fixture.TargetDir;
        HeadlessTestHelpers.Settle();
        using var partlyWritten = new ManualResetEventSlim();
        using var releaseCopy = new ManualResetEventSlim();
        browser.TransferNotificationDelay = Timeout.InfiniteTimeSpan;
        browser.CopyFile = (_, destination) =>
        {
            File.WriteAllBytes(destination, [0]);
            partlyWritten.Set();
            releaseCopy.Wait(TimeSpan.FromSeconds(30));
            File.WriteAllBytes(destination, new byte[4096]);
        };

        Task copy = browser.TransferFilesToDirectoryAsync([(source, false)], fixture.TargetDir, move: false);
        FileSystemItemViewModel listed;
        try
        {
            Assert.That(partlyWritten.Wait(TimeSpan.FromSeconds(30)), Is.True, "the copy must start");
            // As the directory watcher does once the new file appears.
            browser.Refresh();
            listed = browser.Items.Single(item => item.FullPath == copied);
            browser.SelectedItems.Add(listed);
            Assert.That(listed.MediaInfoText.Value, Does.StartWith(MediaFileInfo.FormatFileSize(1)));
        }
        finally
        {
            releaseCopy.Set();
            await ObserveAsync(copy);
        }

        Assert.Multiple(() =>
        {
            Assert.That(browser.Items.Single(item => item.FullPath == copied), Is.SameAs(listed));
            Assert.That(browser.SelectedItems, Is.EqualTo(new[] { listed }));
            Assert.That(listed.MediaInfoText.Value, Does.StartWith(MediaFileInfo.FormatFileSize(4096)));
        });
    }

    // A copy failure is reported once, on the UI thread, after the transfer ends.
    [AvaloniaTest]
    public async Task A_copy_failure_is_reported_on_the_UI_thread()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-copy-failure", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        var shownOnUiThread = new List<bool>();
        using var notifications = new NotificationCapture(TestShell.Notifications, _ =>
            shownOnUiThread.Add(Dispatcher.UIThread.CheckAccess())
        );
        browser.TransferNotificationDelay = Timeout.InfiniteTimeSpan;
        browser.CopyFile = static (_, _) => throw new UnauthorizedAccessException("Access denied.");

        await browser
            .TransferFilesToDirectoryAsync(
                [(fixture.CopySource, false), (fixture.MoveSource, false)],
                fixture.TargetDir,
                move: false
            )
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Title, n.Message)),
                Is.EqualTo(new[] { (NotificationType.Error, Strings.Copy, MessageStrings.OperationFailed) })
            );
            Assert.That(shownOnUiThread, Is.EqualTo(new[] { true }));
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "copy.txt")), Is.False);
        });
    }

    // The editor's start-up fingerprint write would queue behind a transfer and take the next write's turn.
    private static async Task<EditViewModel> OpenSceneWithoutPendingWritesAsync(string name)
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync(name, 320, 180)).Editor;
        await TestShell.WaitForProjectWritesAsync();
        await editor.WaitForMediaFingerprintsAsync();
        return editor;
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch { }
    }

    private static async Task AssertWritesFollowWorkspaceReservation(
        FileBrowserTabViewModel browser,
        string projectRoot,
        bool coversResources
    )
    {
        Fixture fixture = Fixture.Create(projectRoot);
        // These transfers are instant; a slow machine must not show the notification for a long one.
        browser.TransferNotificationDelay = Timeout.InfiniteTimeSpan;
        // Imports land beside the project file, which is not always the folder the scene sits in.
        string resourcesDir = Path.Combine(browser.ProjectDirectory ?? projectRoot, "resources");
        browser.RootPath.Value = fixture.TargetDir;
        HeadlessTestHelpers.Settle();
        using var renameItem = new FileSystemItemViewModel(
            TestShell.Thumbnails,
            fixture.RenameSource,
            isDirectory: false
        );
        using var notifications = new NotificationCapture(TestShell.Notifications);

        IDisposable? mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation();
        Assert.That(mutation, Is.Not.Null, "the workspace must be free before the mutation starts");
        int rejectedWrites;
        using (mutation)
        {
            await browser.TransferFilesToDirectoryAsync([(fixture.CopySource, false)], fixture.TargetDir, move: false);
            await browser.TransferFilesToDirectoryAsync([(fixture.MoveSource, false)], fixture.TargetDir, move: true);
            browser.CreateNewFolder();
            await browser.RenameItemAsync(renameItem, "renamed.txt");
            rejectedWrites = 4;
            if (coversResources)
            {
                await browser.TransferFilesToResourcesAsync([(fixture.CopySource, false)], move: false);
                await browser.TransferFilesToResourcesAsync([(fixture.MoveSource, false)], move: true);
                rejectedWrites += 2;
            }

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "copy.txt")), Is.False, "copy");
                Assert.That(File.Exists(fixture.MoveSource), Is.True, "move");
                Assert.That(File.Exists(fixture.RenameSource), Is.True, "rename");
                Assert.That(Directory.GetDirectories(fixture.TargetDir), Is.Empty, "new folder");
                if (coversResources)
                    Assert.That(Directory.Exists(resourcesDir), Is.False, "resource import");
                Assert.That(
                    notifications.All.Select(n => (n.Type, n.Message)),
                    Is.EqualTo(
                        Enumerable.Repeat((NotificationType.Warning, Strings.FileBrowser_WorkspaceBusy), rejectedWrites)
                    ),
                    "every refused write must tell the user the workspace is busy"
                );
            });
        }

        await browser.TransferFilesToDirectoryAsync([(fixture.CopySource, false)], fixture.TargetDir, move: false);
        await browser.TransferFilesToDirectoryAsync([(fixture.MoveSource, false)], fixture.TargetDir, move: true);
        browser.CreateNewFolder();
        await browser.RenameItemAsync(renameItem, "renamed.txt");
        if (coversResources)
            await browser.TransferFilesToResourcesAsync(
                [(Path.Combine(fixture.SourceDir, "renamed.txt"), false)],
                move: false
            );

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "copy.txt")), Is.True, "copy");
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "move.txt")), Is.True, "move");
            Assert.That(File.Exists(Path.Combine(fixture.SourceDir, "renamed.txt")), Is.True, "rename");
            Assert.That(Directory.GetDirectories(fixture.TargetDir), Has.Length.EqualTo(1), "new folder");
            if (coversResources)
                Assert.That(File.Exists(Path.Combine(resourcesDir, "renamed.txt")), Is.True, "resource import");
            Assert.That(
                notifications.All,
                Has.Count.EqualTo(rejectedWrites),
                "writes on a free workspace must not raise notifications"
            );
        });
    }

    private sealed record Fixture(
        string SourceDir,
        string TargetDir,
        string CopySource,
        string MoveSource,
        string RenameSource
    )
    {
        public static Fixture Create(string projectRoot)
        {
            string sourceDir = Path.Combine(projectRoot, "admission-sources");
            string targetDir = Path.Combine(projectRoot, "admission-target");
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(targetDir);
            var fixture = new Fixture(
                sourceDir,
                targetDir,
                Path.Combine(sourceDir, "copy.txt"),
                Path.Combine(sourceDir, "move.txt"),
                Path.Combine(sourceDir, "rename.txt")
            );
            File.WriteAllText(fixture.CopySource, "copy");
            File.WriteAllText(fixture.MoveSource, "move");
            File.WriteAllText(fixture.RenameSource, "rename");
            return fixture;
        }
    }

    /// <summary>
    /// Stands in for the user: while the confirmation dialog is open a worktree mutation begins, and
    /// then the user confirms. The mutation ends when this is disposed.
    /// </summary>
    private sealed class ConfirmationDuringMutation : IDisposable
    {
        private IDisposable? _mutation;

        public ConfirmationDuringMutation(FileBrowserTabViewModel browser)
        {
            browser.ConfirmAsync = _ =>
            {
                _mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation();
                Assert.That(_mutation, Is.Not.Null, "the workspace must be free while the dialog is open");
                Confirmed = true;
                return Task.FromResult(FAContentDialogResult.Primary);
            };
        }

        public bool Confirmed { get; private set; }

        public void Dispose() => _mutation?.Dispose();
    }

    /// <summary>
    /// A document opened through a plugin's <see cref="EditorExtension"/>, so its editor context is
    /// one the host did not author but does own, exactly as a real out-of-tree editor would be.
    /// </summary>
    private sealed class PluginEditorTab : IDisposable
    {
        private readonly PluginDocument _document;

        private PluginEditorTab(PluginDocument document, IEditorContext context)
        {
            _document = document;
            Context = context;
        }

        public IEditorContext Context { get; }

        public static async Task<PluginEditorTab> OpenAsync(string projectRoot)
        {
            var document = new PluginDocument
            {
                Uri = new Uri(Path.Combine(projectRoot, "document" + PluginEditorExtension.FileExtension)),
            };
            TestShell.Extensions.AddExtensions(PluginPackageId, [PluginEditorExtension.Instance]);
            try
            {
                TestShell.Editor.ActivateTabItem(document);
                HeadlessTestHelpers.Settle();
                Assert.That(TestShell.Editor.TryGetTabItem(document, out EditorTabItem? tab), Is.True);
                Assert.That(tab!.Context.Value, Is.TypeOf<PluginEditorContext>());
                return new PluginEditorTab(document, tab.Context.Value);
            }
            catch
            {
                TestShell.Extensions.RemoveExtensions(PluginPackageId);
                throw;
            }
        }

        public void Dispose()
        {
            try
            {
                TestShell.Editor.CloseTabItem(_document).AsTask().GetAwaiter().GetResult();
            }
            finally
            {
                TestShell.Extensions.RemoveExtensions(PluginPackageId);
            }
        }
    }

    private sealed class PluginEditorExtension : EditorExtension
    {
        public const string FileExtension = ".admissiondoc";

        public static readonly PluginEditorExtension Instance = new();

        public override string Name => "FileBrowserWriteAdmissionPluginEditor";

        public override string DisplayName => Name;

        public override FilePickerFileType GetFilePickerFileType() => new(Name) { Patterns = ["*" + FileExtension] };

        public override FAIconSource? GetIcon() => null;

        public override bool TryCreateEditor(CoreObject obj, [NotNullWhen(true)] out Control? editor)
        {
            editor = null;
            return false;
        }

        public override bool TryCreateContext(
            CoreObject obj,
            IEditorContextServices services,
            [NotNullWhen(true)] out IEditorContext? context
        )
        {
            context = new PluginEditorContext(obj);
            return true;
        }

        public override bool MatchFileExtension(string ext) => ext == FileExtension;
    }

    /// <summary>An editor context the host did not author: it serves no host services at all.</summary>
    private sealed class PluginEditorContext(CoreObject document) : IEditorContext
    {
        public CoreObject Object => document;

        public EditorExtension Extension => PluginEditorExtension.Instance;

        public IReactiveProperty<bool> IsEnabled { get; } = new ReactivePropertySlim<bool>(true);

        public T? FindToolTab<T>(Func<T, bool> condition)
            where T : IToolContext => default;

        public T? FindToolTab<T>()
            where T : IToolContext => default;

        public bool OpenToolTab(IToolContext item) => false;

        public void CloseToolTab(IToolContext item) { }

        public object? GetService(Type serviceType) =>
            serviceType == typeof(Beutl.Services.INotificationService) ? TestShell.Notifications
            : serviceType == typeof(Beutl.Media.FontManager) ? TestShell.FontManager
            : serviceType == typeof(Beutl.Media.Decoding.DecoderRegistry) ? TestShell.Decoders
            : TestShell.MainViewModel.AppServices.GetService(serviceType);

        public void Dispose() => IsEnabled.Dispose();
    }

    private sealed class PluginDocument : CoreObject;
}
