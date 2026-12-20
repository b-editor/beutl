using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Clients;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.Styling.Themes;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Editor.Components.MissingMediaTab.Views;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.Pages.SettingsPages;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Moq;
using SkiaSharp;
using static Beutl.HeadlessUITests.SharedMediaFolderCloneTestSupport;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// Produces PNG captures of the shared media folder UI for manual design review; not a regression test.
[TestFixture, NonParallelizable]
[Explicit("Produces PNG captures for manual design review; not a regression test.")]
public sealed class SharedMediaFolderCaptureTests
{
    [AvaloniaTest]
    public async Task Capture_shared_media_folder_ui()
    {
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
        await CaptureSettingsSectionAsync();
        await CaptureFileBrowserMenuAsync();
        await CaptureFolderNoticeAndMissingMediaTabAsync();
        await CaptureRemoteMismatchAsync();
    }

    private static async Task CaptureSettingsSectionAsync()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-capture-settings-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            string archive = Path.Combine(work, "archive");
            string clips = Directory.CreateDirectory(Path.Combine(work, "clips")).FullName;
            await GitTestSupport.RunGitAsync(gitPath, clips, "init", "-b", "main");
            await GitTestSupport.RunGitAsync(
                gitPath,
                clips,
                "remote",
                "add",
                "origin",
                "https://beutl.example/api/v3/git/1234.git");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            configuration.EditorConfig.SharedMediaFolders["archive"] = archive;
            configuration.EditorConfig.SharedMediaFolders["clips"] = clips;
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                new GitInstallationLocator(
                    new VersionControlConfig { GitExecutablePath = { Value = gitPath } }),
                Path.Combine(work, "media"));
            await service.RefreshRemotesAsync(CancellationToken.None);
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications: null);
            GitRepositorySummary bRoll = CaptureRepository("b-roll");
            GitRepositorySummary interviews = CaptureRepository("interviews");
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
                Task.FromResult<IReadOnlyList<GitRepositorySummary>>([bRoll, interviews]);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 820 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                ScrollViewer scroll = page.GetVisualDescendants().OfType<ScrollViewer>().First();
                scroll.ScrollToEnd();
                HeadlessTestHelpers.Render(5);
                string repositoryText = string.Format(
                    SettingsStrings.SharedMediaFolder_Repository,
                    "https://beutl.example/api/v3/git/1234.git");
                Assert.That(
                    page.GetVisualDescendants().OfType<TextBlock>()
                        .Any(text => text.Text == repositoryText && text.IsEffectivelyVisible),
                    Is.True,
                    "The repository line did not show.");
                ThemeCaptureTests.Capture(window, "shared-media-folders-settings.png");

                OptionsDisplayItem footageRow = page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                    .Single(row => row.DataContext is SharedMediaFolderRowViewModel item && item.Name == "footage");
                footageRow.BringIntoView();
                HeadlessTestHelpers.Render(3);
                Button more = footageRow.ActionButton!.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Flyout is FAMenuFlyout);
                var menu = (FAMenuFlyout)more.Flyout!;
                Point point = more.TranslatePoint(
                    new Point(more.Bounds.Width / 2, more.Bounds.Height / 2),
                    window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                HeadlessTestHelpers.Render(5);
                FAMenuFlyoutItem publish = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                Assert.Multiple(() =>
                {
                    Assert.That(menu.IsOpen, Is.True, "The settings menu did not open.");
                    Assert.That(publish.IsVisible, Is.True);
                });
                ThemeCaptureTests.Capture(window, "shared-media-folder-settings-menu.png");
                menu.Hide();
                HeadlessTestHelpers.Render(3);

                // Room below the new row, so its menu opens downward without covering the buttons above it.
                page.Margin = new Avalonia.Thickness(0, 0, 0, 150);
                HeadlessTestHelpers.Render(3);
                scroll.ScrollToEnd();
                HeadlessTestHelpers.Render(3);
                Button cloneButton = page.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "CloneSharedMediaFolderButton");
                cloneButton.BringIntoView();
                HeadlessTestHelpers.Render(3);
                var cloneMenu = (FAMenuFlyout)cloneButton.Flyout!;
                HeadlessTestHelpers.Click(cloneButton, move: true, ticks: 5);
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render(2);
                    return cloneMenu.IsOpen
                        && cloneMenu.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text)
                            .SequenceEqual(new[] { "b-roll", "interviews" });
                }, message: "The clone menu did not open with the candidates.");
                HeadlessTestHelpers.Render(5);
                ThemeCaptureTests.Capture(window, "shared-media-folder-clone-menu.png");
                cloneMenu.Hide();
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task CaptureFileBrowserMenuAsync()
    {
        await TestReset.ResetShellAsync();
        string work = Directory.CreateTempSubdirectory("beutl-shared-capture-browser-").FullName;
        var config = new EditorConfig();
        using var host = new SharedMediaFolderService(config);
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            File.WriteAllText(Path.Combine(folder, "clip.txt"), "clip");
            Mock<IEditorContext> context = TestShell.CreateEditorContextMock();
            context.Setup(service => service.GetService(typeof(ISharedMediaFolderHost))).Returns(host);
            using var viewModel = new FileBrowserTabViewModel(context.Object);
            var view = new FileBrowserTabView { DataContext = viewModel };
            var window = new Window { Content = view, Width = 520, Height = 420 };
            try
            {
                viewModel.ViewMode.Value = FileBrowserViewMode.List;
                viewModel.RootPath.Value = work;
                window.Show();
                HeadlessTestHelpers.Render(3);
                FileSystemItemViewModel item = viewModel.Items.Single(entry => entry.FullPath == folder);
                Border border = view.GetVisualDescendants().OfType<Border>()
                    .Single(entry => entry.Classes.Contains("file-item") && ReferenceEquals(entry.DataContext, item));
                Point point = border.TranslatePoint(new Point(8, border.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                HeadlessTestHelpers.Render(5);
                Assert.That(((FAMenuFlyout)border.ContextFlyout!).IsOpen, Is.True);
                ThemeCaptureTests.Capture(window, "shared-media-folder-file-browser-menu.png");
                border.ContextFlyout!.Hide();
            }
            finally
            {
                window.Close();
                viewModel.Dispose();
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task CaptureFolderNoticeAndMissingMediaTabAsync()
    {
        await TestReset.ResetShellAsync();
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-capture-notice-").FullName;
        try
        {
            const string remote = "https://beutl.example/api/v3/git/1234.git";
            SharedMediaFolderCloneFixture fixture = await PrepareAsync(
                gitPath,
                work,
                "SharedCapture",
                [("logo.png", CreateLogoPng())],
                (scene, editor, footage) =>
                {
                    using (editor.HistoryManager.SuppressRecording())
                        AddImageElement(scene, Path.Combine(footage, "logo.png"));
                },
                gitOrigin: null,
                listedRemote: remote);
            var view = new MainView { DataContext = TestShell.MainViewModel };
            var window = new Window { Width = 1280, Height = 760 };
            Window? missingWindow = null;
            try
            {
                window.Show();
                window.Content = view;
                TestShell.Editor.Window = window;
                HeadlessTestHelpers.Render(5);
                fixture.Editor.NotifyMissingMedia();
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return view.NotificationPanel.Children.OfType<FAInfoBar>()
                        .Any(bar => bar.Title == Strings.SharedMediaFolder && bar.Opacity > 0.99);
                }, message: "The shared media folder notice did not show.");
                await Task.Delay(300);
                HeadlessTestHelpers.Render(5);
                FAInfoBar notice = view.NotificationPanel.Children.OfType<FAInfoBar>()
                    .Single(bar => bar.Title == Strings.SharedMediaFolder);
                Assert.Multiple(() =>
                {
                    Assert.That(notice.ActionButton, Is.InstanceOf<Panel>());
                    Button[] actions = ((Panel)notice.ActionButton!).Children.OfType<Button>().ToArray();
                    Assert.That(actions.Any(button => Equals(button.Content, MissingMediaStrings.CloneFolder)), Is.True);
                    Assert.That(actions.Any(button => Equals(button.Content, MissingMediaStrings.ChooseFolder)), Is.True);
                });
                ThemeCaptureTests.Capture(window, "shared-media-folder-notice.png");

                using var missing = new MissingMediaViewModel(fixture.Editor);
                var missingView = new MissingMediaView { DataContext = missing };
                missingWindow = new Window { Content = missingView, Width = 360, Height = 560 };
                missingWindow.Show();
                HeadlessTestHelpers.Render(5);
                Border folderRow = missingView.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Name == "MissingMediaFolderRow");
                Button cloneButton = folderRow.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "CloneFolderButton");
                Assert.That(cloneButton.IsEffectivelyVisible, Is.True, "The Clone action did not show.");
                ThemeCaptureTests.Capture(missingWindow, "shared-media-folder-missing-media-tab.png");
            }
            finally
            {
                missingWindow?.Close();
                if (TestShell.Editor.Window == window) TestShell.Editor.Window = null;
                window.Close();
            }
        }
        finally
        {
            await CleanupAsync(work);
        }
    }

    private static async Task CaptureRemoteMismatchAsync()
    {
        await TestReset.ResetShellAsync();
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        string work = Directory.CreateTempSubdirectory("beutl-shared-capture-mismatch-").FullName;
        try
        {
            const string listed = "https://beutl.example/api/v3/git/1234.git";
            string origin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                git.GitPath,
                Path.Combine(work, "origin.git"));
            SharedMediaFolderCloneFixture fixture = await PrepareAsync(
                git.GitPath,
                work,
                "SharedMismatch",
                [("logo.png", CreateLogoPng())],
                (scene, editor, footage) =>
                {
                    using (editor.HistoryManager.SuppressRecording())
                        AddImageElement(scene, Path.Combine(footage, "logo.png"));
                },
                gitOrigin: origin,
                listedRemote: listed,
                keepFolder: true);
            // The warning names the remote this computer's folder came from, which a user sees as a URL. The local
            // origin was only there to push the media.
            const string thisComputer = "https://github.com/example-studio/footage.git";
            await GitTestSupport.RunGitAsync(git.GitPath, fixture.Footage, "remote", "set-url", "origin", thisComputer);
            await SharedMediaFolderCloneTestSupport.Service.RefreshRemotesAsync(CancellationToken.None);
            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
            var view = new MainView { DataContext = TestShell.MainViewModel };
            var window = new Window { Width = 1280, Height = 760 };
            try
            {
                window.Show();
                window.Content = view;
                TestShell.Editor.Window = window;
                HeadlessTestHelpers.Render(5);
                await TestShell.Project.OpenProject(fixture.ProjectPath);
                HeadlessTestHelpers.Settle();
                if (TestShell.Project.CurrentProject.Value is { } project)
                {
                    Scene scene = project.Items.OfType<Scene>().Single();
                    TestShell.Editor.ActivateTabItem(scene);
                    HeadlessTestHelpers.Settle();
                }
                string expected = string.Format(
                    MissingMediaStrings.RemoteMismatch,
                    "footage",
                    thisComputer,
                    listed);
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return view.NotificationPanel.Children.OfType<FAInfoBar>()
                        .Any(bar => bar.Title == Strings.SharedMediaFolder
                                    && bar.Message == expected
                                    && bar.Opacity > 0.99);
                }, message: "The remote mismatch warning did not show.");
                await Task.Delay(300);
                HeadlessTestHelpers.Render(5);
                ThemeCaptureTests.Capture(window, "shared-media-folder-remote-mismatch.png");
            }
            finally
            {
                if (TestShell.Editor.Window == window) TestShell.Editor.Window = null;
                window.Close();
            }
        }
        finally
        {
            await CleanupAsync(work);
        }
    }

    private static GitRepositorySummary CaptureRepository(string name)
    {
        string id = Guid.NewGuid().ToString("D");
        var timestamp = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        return new GitRepositorySummary(
            id, name, $"https://beutl.example/api/v3/git/{id}.git", timestamp, timestamp)
        {
            Kind = GitRepositoryKinds.Media,
        };
    }

    private static byte[] CreateLogoPng()
    {
        using var image = new SKBitmap(8, 8);
        image.Erase(SKColors.Coral);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
