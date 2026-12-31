using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Editor.Components.MissingMediaTab.Views;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Moq;
using SkiaSharp;
using static Beutl.HeadlessUITests.GitTestSupport;
using static Beutl.HeadlessUITests.SharedMediaFolderCloneTestSupport;
using static Beutl.HeadlessUITests.SharedMediaRepositoryServiceTests;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SharedMediaFolderNoticeTests
{
    private static string WritePng(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = new SKBitmap(4, 4);
        image.Erase(SKColors.Red);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        using FileStream stream = File.Create(path);
        data.SaveTo(stream);
        return path;
    }

    private static string[] SourcePaths(Scene scene)
        => [.. scene.Children.SelectMany(element => element.Objects).OfType<SourceImage>()
            .Select(source => source.Source.Value!.Uri.LocalPath)];

    [AvaloniaTest]
    public async Task An_absent_folder_shows_one_notice_and_choosing_it_resolves_the_media()
    {
        await TestReset.ResetShellAsync();
        string work = Directory.CreateDirectory(
            Path.Combine(BeutlHomeIsolation.CurrentHome!, "shared-notice-" + Guid.NewGuid().ToString("N"))).FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        string media = WritePng(Path.Combine(footage, "logo.png"));
        string otherMissing = Path.Combine(work, "elsewhere", "other.png");
        string moved = Path.Combine(work, "moved-footage");
        GlobalConfiguration configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        Window? window = null;
        TopLevel? previousTopLevel = AppHelper.OverrideTopLevel;
        try
        {
            // Registering starts git in the folder; wait for it, or Windows may refuse to move the folder.
            await Service.RefreshRemotesAsync(CancellationToken.None);
            var (project, first, firstEditor) = await TestShell.OpenNewSceneAsync("SharedNotice", reset: false);
            Assert.That((await TestShell.AddElementAsync(firstEditor,
                () => new SourceImage { Source = { Value = ImageSource.Open(media) } },
                MediaTime.Zero, MediaTime.FromSeconds(1))).IsSuccess, Is.True);
            Assert.That((await TestShell.AddElementAsync(firstEditor,
                () => new SourceImage { Source = { Value = ImageSource.Open(otherMissing) } },
                MediaTime.Zero, MediaTime.FromSeconds(1))).IsSuccess, Is.True);

            string root = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            string secondDir = Directory.CreateDirectory(Path.Combine(root, "Second")).FullName;
            var second = new Scene(640, 480, "Second")
            {
                Uri = UriHelper.CreateFromPath(Path.Combine(secondDir, "Second.scene")),
                Duration = { Value = MediaTime.FromSeconds(2) },
            };
            var clip = new Element
            {
                Uri = UriHelper.CreateFromPath(Path.Combine(secondDir, "clip.belm")),
                Length = { Value = MediaTime.FromSeconds(1) },
            };
            clip.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(media) } });
            second.Children.Add(clip);
            using (TestShell.Editor.SuppressProjectItemActivation())
                project.Items.Add(second);
            CoreSerializer.StoreToUri(second, second.Uri);
            Assert.That(await firstEditor.SaveAsync(), Is.True);
            await TestShell.WaitForAutoSavesAsync(firstEditor);
            await firstEditor.WaitForMediaFingerprintsAsync();
            Directory.Move(footage, moved);
            TestShell.Editor.ActivateTabItem(second);
            HeadlessTestHelpers.Settle();
            var secondEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            firstEditor.NotifyMissingMedia();
            secondEditor.NotifyMissingMedia();
            string folderMessage = string.Format(MissingMediaStrings.SharedMediaFolderMissing, "footage");
            string missingMessage = string.Format(MissingMediaStrings.NotificationMessage, "SharedNotice", 1);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                notifications.All.Any(notification => notification.Message == folderMessage)
                && notifications.All.Any(notification => notification.Message == missingMessage));

            Notification folderNotice = notifications.All.Single(notification => notification.Message == folderMessage);
            Notification missingNotice = notifications.All.Single(notification => notification.Message == missingMessage);
            Assert.Multiple(() =>
            {
                Assert.That(folderNotice.Type, Is.EqualTo(NotificationType.Warning));
                Assert.That(folderNotice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                Assert.That(folderNotice.Expiration, Is.EqualTo(Timeout.InfiniteTimeSpan));
                Assert.That(folderNotice.Actions, Has.Count.EqualTo(1));
                Assert.That(folderNotice.Actions![0].Text, Is.EqualTo(MissingMediaStrings.ChooseFolder));
                Assert.That(folderNotice.Actions[0].DismissOnInvoke, Is.False);
                Assert.That(notifications.All.Count(notification => notification.Message == folderMessage), Is.EqualTo(1));
                Assert.That(notifications.All.Count(notification => notification.Title == MissingMediaStrings.Title),
                    Is.EqualTo(1));
            });

            window = new Window { Content = new EditView { DataContext = firstEditor }, Width = 1000, Height = 700 };
            var folder = new Mock<IStorageFolder>();
            folder.Setup(item => item.Path).Returns(new Uri(moved));
            var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
            storage.Setup(provider => provider.OpenFolderPickerAsync(It.IsAny<FolderPickerOpenOptions>()))
                .ReturnsAsync(() => new[] { folder.Object });
            TestStorageProviderFactory.SetProvider(window, storage.Object);
            window.Show();
            HeadlessTestHelpers.Render(3);
            AppHelper.OverrideTopLevel = window;

            folderNotice.Actions![0].Callback();
            await HeadlessTestHelpers.WaitUntilAsync(() => folderNotice.CancellationToken.IsCancellationRequested);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => SourcePaths(first).Contains(Path.Combine(moved, "logo.png"))
                      && SourcePaths(second).SequenceEqual(new[] { Path.Combine(moved, "logo.png") }));

            Assert.Multiple(() =>
            {
                Assert.That(configuration.EditorConfig.SharedMediaFolders["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(moved)));
                Assert.That(missingNotice.CancellationToken.IsCancellationRequested, Is.False);
                Assert.That(notifications.All.Count(notification => notification.Message == folderMessage), Is.EqualTo(1));
                storage.Verify(provider => provider.OpenFolderPickerAsync(
                    It.Is<FolderPickerOpenOptions>(options => !options.AllowMultiple)), Times.Once);
            });
        }
        finally
        {
            AppHelper.OverrideTopLevel = previousTopLevel;
            window?.Close();
            configuration.EditorConfig.SharedMediaFolders.Remove("footage");
            await TestReset.ResetShellAsync();
            if (Directory.Exists(work)) TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task The_folder_notice_lists_download_destinations_and_downloads_to_the_chosen_one()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        string work = Directory.CreateTempSubdirectory("beutl-shared-notice-menu-").FullName;
        var arrived = new List<SharedMediaFolderArrivedEventArgs>();
        void OnArrived(object? sender, SharedMediaFolderArrivedEventArgs e)
        {
            lock (arrived)
                arrived.Add(e);
        }

        bool HasArrived()
        {
            lock (arrived)
                return arrived.Count > 0;
        }

        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "origin.git"));
            // Before the scene reopens: its first missing-media scan can show the notice at once, and the notice
            // already shows its destinations, so the capture and the second folder come first.
            string other = Directory.CreateDirectory(Path.Combine(work, "other", "source")).FullName;
            TestShell.Configuration.EditorConfig.SharedMediaFolders["other"] = other;
            using var notifications = new NotificationCapture(TestShell.Notifications);
            SharedMediaFolderCloneFixture fixture = await PrepareAsync(
                git.GitPath,
                work,
                "SharedNoticeMenu",
                [("logo.png", Png)],
                (scene, editor, footage) =>
                {
                    using (editor.HistoryManager.SuppressRecording())
                        AddImageElement(scene, Path.Combine(footage, "logo.png"));
                },
                gitOrigin: origin,
                listedRemote: origin);
            Service.FolderArrived += OnArrived;
            try
            {
                fixture.Editor.NotifyMissingMedia();
                await fixture.Editor.WaitForMissingMediaAsync();
                string folderMessage = string.Format(
                    MissingMediaStrings.SharedMediaFolderMissingWithRemote,
                    "footage",
                    origin,
                    fixture.Footage);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(notification => notification.Message == folderMessage),
                    TimeSpan.FromSeconds(30),
                    "The absent folder notice was not shown.");
                Notification folderNotice = notifications.All.Single(
                    notification => notification.Message == folderMessage);
                NotificationAction download = folderNotice.Actions!
                    .Single(action => action.Text == MissingMediaStrings.CloneFolder);
                IReadOnlyList<string> destinations = Service.GetDownloadDestinations("footage");
                string chosen = destinations[^1];
                NotificationAction[] items = download.MenuItems!.ToArray();
                Assert.Multiple(() =>
                {
                    Assert.That(chosen, Is.EqualTo(Path.Combine(work, "other", "footage")));
                    Assert.That(download.DismissOnInvoke, Is.False);
                    Assert.That(items.Select(item => item.Text), Is.EqualTo(
                        SharedMediaDownloadMenu.FormatDestinations(destinations)
                            .Append(Strings.SharedMediaFolder_DownloadElsewhere).ToArray()));
                    Assert.That(items.All(item => !item.DismissOnInvoke), Is.True);
                    Assert.That(destinations[0], Is.EqualTo(Path.TrimEndingDirectorySeparator(fixture.Footage)));
                });

                NotificationAction chosenItem = items[destinations.Count - 1];
                chosenItem.Callback();
                // The notice can close before the arrival is announced.
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => File.Exists(Path.Combine(chosen, "logo.png"))
                        && folderNotice.CancellationToken.IsCancellationRequested
                        && HasArrived(),
                    TimeSpan.FromSeconds(30),
                    "The folder did not download to the chosen destination.");
                SharedMediaFolderArrivedEventArgs[] arrival;
                lock (arrived)
                    arrival = arrived.ToArray();
                Assert.Multiple(() =>
                {
                    Assert.That(File.ReadAllBytes(Path.Combine(chosen, "logo.png")), Is.EqualTo(Png));
                    Assert.That(TestShell.Configuration.EditorConfig.SharedMediaFolders["footage"],
                        Is.EqualTo(chosen));
                    Assert.That(arrival, Has.Length.EqualTo(1));
                    Assert.That(arrival[0].Name, Is.EqualTo("footage"));
                    Assert.That(arrival[0].Location, Is.EqualTo(chosen));
                    Assert.That(Service.Current.GetRemote("footage"), Is.EqualTo(origin));
                });
            }
            finally
            {
                Service.FolderArrived -= OnArrived;
            }
        }
        finally
        {
            TestShell.Configuration.EditorConfig.SharedMediaFolders.Remove("other");
            await CleanupAsync(work);
        }
    }

    [AvaloniaTest]
    public async Task Choose_folder_still_works_after_the_scene_that_showed_the_notice_closes()
    {
        await TestReset.ResetShellAsync();
        string work = Directory.CreateDirectory(
            Path.Combine(BeutlHomeIsolation.CurrentHome!, "shared-notice-closed-" + Guid.NewGuid().ToString("N"))).FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        string media = WritePng(Path.Combine(footage, "logo.png"));
        string moved = Path.Combine(work, "moved-footage");
        GlobalConfiguration configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        string folderMessage = string.Format(MissingMediaStrings.SharedMediaFolderMissing, "footage");
        Window? window = null;
        TopLevel? previousTopLevel = AppHelper.OverrideTopLevel;
        try
        {
            // Registering starts git in the folder; wait for it, or Windows may refuse to move the folder.
            await Service.RefreshRemotesAsync(CancellationToken.None);
            var (project, _, firstEditor) = await TestShell.OpenNewSceneAsync("SharedNoticeClosed", reset: false);
            Assert.That((await TestShell.AddElementAsync(firstEditor,
                () => new SourceImage { Source = { Value = ImageSource.Open(media) } },
                MediaTime.Zero, MediaTime.FromSeconds(1))).IsSuccess, Is.True);
            string root = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            string secondDir = Directory.CreateDirectory(Path.Combine(root, "Second")).FullName;
            var second = new Scene(640, 480, "Second")
            {
                Uri = UriHelper.CreateFromPath(Path.Combine(secondDir, "Second.scene")),
                Duration = { Value = MediaTime.FromSeconds(2) },
            };
            var clip = new Element
            {
                Uri = UriHelper.CreateFromPath(Path.Combine(secondDir, "clip.belm")),
                Length = { Value = MediaTime.FromSeconds(1) },
            };
            clip.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(media) } });
            second.Children.Add(clip);
            using (TestShell.Editor.SuppressProjectItemActivation())
                project.Items.Add(second);
            CoreSerializer.StoreToUri(second, second.Uri);
            Assert.That(await firstEditor.SaveAsync(), Is.True);
            await TestShell.WaitForAutoSavesAsync(firstEditor);
            await firstEditor.WaitForMediaFingerprintsAsync();
            // #6764: a file that this check has found was not looked for again.
            await firstEditor.WaitForMissingMediaAsync();
            Directory.Move(footage, moved);

            EditorTabItem firstTab = TestShell.Editor.SelectedTabItem.Value!;
            firstEditor.NotifyMissingMedia();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                notifications.All.Any(notification => notification.Message == folderMessage));
            Notification folderNotice = notifications.All.Single(notification => notification.Message == folderMessage);
            TestShell.Editor.ActivateTabItem(second);
            HeadlessTestHelpers.Settle();
            var secondEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            await TestShell.Editor.CloseTabItem(firstTab, saveChanges: false);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(firstEditor.IsDisposingOrDisposed, Is.True);
                Assert.That(folderNotice.CancellationToken.IsCancellationRequested, Is.False);
            });

            window = new Window { Content = new EditView { DataContext = secondEditor }, Width = 1000, Height = 700 };
            var folder = new Mock<IStorageFolder>();
            folder.Setup(item => item.Path).Returns(new Uri(moved));
            var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
            storage.Setup(provider => provider.OpenFolderPickerAsync(It.IsAny<FolderPickerOpenOptions>()))
                .ReturnsAsync(() => new[] { folder.Object });
            TestStorageProviderFactory.SetProvider(window, storage.Object);
            window.Show();
            HeadlessTestHelpers.Render(3);
            AppHelper.OverrideTopLevel = window;

            folderNotice.Actions![0].Callback();
            await HeadlessTestHelpers.WaitUntilAsync(() => folderNotice.CancellationToken.IsCancellationRequested);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => SourcePaths(second).SequenceEqual(new[] { Path.Combine(moved, "logo.png") }));
            Assert.That(configuration.EditorConfig.SharedMediaFolders["footage"],
                Is.EqualTo(Path.TrimEndingDirectorySeparator(moved)));
        }
        finally
        {
            AppHelper.OverrideTopLevel = previousTopLevel;
            window?.Close();
            configuration.EditorConfig.SharedMediaFolders.Remove("footage");
            await TestReset.ResetShellAsync();
            if (Directory.Exists(work)) TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task A_folder_that_moves_while_its_project_is_open_is_noticed_on_the_way_back_to_Beutl()
    {
        string work = Directory.CreateDirectory(
            Path.Combine(BeutlHomeIsolation.CurrentHome!, "shared-notice-back-" + Guid.NewGuid().ToString("N"))).FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        string media = WritePng(Path.Combine(footage, "logo.png"));
        string moved = Path.Combine(work, "moved-footage");
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true);
        GlobalConfiguration configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        try
        {
            // Registering starts git in the folder; wait for it, or Windows may refuse to move the folder.
            await Service.RefreshRemotesAsync(CancellationToken.None);
            await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("shared-back"));
            EditViewModel editor = TwoMainWindows.EditorOf(windows[0]);
            Assert.That((await TestShell.AddElementAsync(editor,
                () => new SourceImage { Source = { Value = ImageSource.Open(media) } },
                MediaTime.Zero, MediaTime.FromSeconds(1))).IsSuccess, Is.True);
            await editor.WaitForMediaFingerprintsAsync();
            await editor.WaitForMissingMediaAsync();
            Assert.That(windows.NotificationsIn(windows[0]), Has.None.EqualTo(Strings.SharedMediaFolder));

            Directory.Move(footage, moved);
            windows.Use(windows[0]);
            await HeadlessTestHelpers.WaitUntilAsync(() => windows.NotificationsIn(windows[0]).Contains(Strings.SharedMediaFolder));
            Directory.Move(moved, footage);
            windows.Use(windows[0]);
            await HeadlessTestHelpers.WaitUntilAsync(() => !windows.NotificationsIn(windows[0]).Contains(Strings.SharedMediaFolder));
        }
        finally
        {
            configuration.EditorConfig.SharedMediaFolders.Remove("footage");
            if (Directory.Exists(work)) TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task A_dismissed_folder_notice_stays_closed_until_the_project_opens_again()
    {
        await TestReset.ResetShellAsync();
        string work = Directory.CreateDirectory(
            Path.Combine(BeutlHomeIsolation.CurrentHome!, "shared-notice-dismiss-" + Guid.NewGuid().ToString("N"))).FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        string media = WritePng(Path.Combine(footage, "logo.png"));
        string moved = Path.Combine(work, "moved-footage");
        GlobalConfiguration configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        string folderMessage = string.Format(MissingMediaStrings.SharedMediaFolderMissing, "footage");
        try
        {
            // Registering starts git in the folder; wait for it, or Windows may refuse to move the folder.
            await Service.RefreshRemotesAsync(CancellationToken.None);
            var (project, scene, editor) = await TestShell.OpenNewSceneAsync("SharedDismiss", reset: false);
            Assert.That((await TestShell.AddElementAsync(editor,
                () => new SourceImage { Source = { Value = ImageSource.Open(media) } },
                MediaTime.Zero, MediaTime.FromSeconds(1))).IsSuccess, Is.True);
            Assert.That(await editor.SaveAsync(), Is.True);
            await TestShell.WaitForAutoSavesAsync(editor);
            await editor.WaitForMediaFingerprintsAsync();
            string projectFile = project.Uri!.LocalPath;
            await TestShell.Project.CloseProjectAsync();
            Directory.Move(footage, moved);

            await TestShell.Project.OpenProject(projectFile);
            HeadlessTestHelpers.Settle();
            Project reopened = TestShell.Project.CurrentProject.Value!;
            Scene reopenedScene = reopened.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(reopenedScene);
            HeadlessTestHelpers.Settle();
            editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            editor.NotifyMissingMedia();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                notifications.All.Any(notification => notification.Message == folderMessage));
            Notification first = notifications.All.Single(notification => notification.Message == folderMessage);

            first.OnClose?.Invoke();
            await HeadlessTestHelpers.WaitUntilAsync(() => first.CancellationToken.IsCancellationRequested);
            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            Assert.That(notifications.All.Count(notification => notification.Message == folderMessage), Is.EqualTo(1));

            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
            while (notifications.All.TryDequeue(out _)) { }
            await TestShell.Project.OpenProject(projectFile);
            HeadlessTestHelpers.Settle();
            Project second = TestShell.Project.CurrentProject.Value!;
            TestShell.Editor.ActivateTabItem(second.Items.OfType<Scene>().Single());
            HeadlessTestHelpers.Settle();
            editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            editor.NotifyMissingMedia();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                notifications.All.Any(notification => notification.Message == folderMessage));
            Notification secondNotice = notifications.All.Single(notification => notification.Message == folderMessage);
            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
            await HeadlessTestHelpers.WaitUntilAsync(() => secondNotice.CancellationToken.IsCancellationRequested);
        }
        finally
        {
            configuration.EditorConfig.SharedMediaFolders.Remove("footage");
            await TestReset.ResetShellAsync();
            if (Directory.Exists(work)) TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task Folder_notice_and_missing_media_row_show_the_listed_remote_without_credentials()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        string work = Directory.CreateTempSubdirectory("beutl-shared-remote-label-").FullName;
        const string Listed = "https://user:token@github.com/example/footage.git";
        const string Remote = "https://github.com/example/footage.git";
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            SharedMediaFolderCloneFixture fixture = await PrepareAsync(
                git.GitPath,
                work,
                "SharedRemoteLabel",
                [("logo.png", Png)],
                (scene, editor, footage) =>
                {
                    using (editor.HistoryManager.SuppressRecording())
                        AddImageElement(scene, Path.Combine(footage, "logo.png"));
                },
                gitOrigin: null,
                listedRemote: Listed);
            fixture.Editor.NotifyMissingMedia();
            await fixture.Editor.WaitForMissingMediaAsync();
            string expectedMessage = string.Format(
                MissingMediaStrings.SharedMediaFolderMissingWithRemote,
                "footage",
                Remote,
                Path.TrimEndingDirectorySeparator(fixture.Footage));
            await HeadlessTestHelpers.WaitUntilAsync(
                () => notifications.All.Any(notification => notification.Message == expectedMessage),
                TimeSpan.FromSeconds(30),
                "The absent folder notice did not show the listed remote.");

            using var viewModel = new MissingMediaViewModel(fixture.Editor);
            MissingMediaFolderRowViewModel folderRow = viewModel.FolderRows.Single();
            var view = new MissingMediaView { DataContext = viewModel };
            var window = new Window { Content = view, Width = 480, Height = 600 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                Border rowView = view.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Name == "MissingMediaFolderRow");
                TextBlock remoteText = rowView.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => text.Name == "MissingMediaFolderRemote");
                string expectedRemoteText = string.Format(MissingMediaStrings.RemoteLabel, Remote);
                Assert.Multiple(() =>
                {
                    Assert.That(folderRow.Remote, Is.EqualTo(Remote));
                    Assert.That(folderRow.RemoteText, Is.EqualTo(expectedRemoteText));
                    Assert.That(remoteText.Text, Is.EqualTo(expectedRemoteText));
                    Assert.That(remoteText.IsEffectivelyVisible, Is.True);
                    Assert.That(remoteText.Text, Does.Not.Contain("token"));
                    Assert.That(expectedMessage, Does.Not.Contain("token"));
                });
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            await CleanupAsync(work);
        }
    }
}
