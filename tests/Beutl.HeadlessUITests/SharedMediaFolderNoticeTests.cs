using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Platform.Storage;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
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
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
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
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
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
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
    }
}
