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
        await CaptureSettingsListAndMenuAsync();
        await CaptureSettingsDownloadingAsync();
        await CaptureSettingsFailedAsync();
        await CaptureSettingsMissingCanDownloadAsync();
        await CaptureSettingsLoadingAsync();
        await CaptureSettingsListFailedAsync();
        await CaptureFileBrowserMenuAsync();
        await CaptureFolderNoticeAndMissingMediaTabAsync();
        await CaptureRemoteMismatchAsync();
    }

    private static string CreateCaptureWork(string label)
    {
        string root = Directory.Exists("/tmp") ? "/tmp" : Path.GetTempPath();
        string path = Path.Combine(root, $"b-{label}-{Guid.NewGuid().ToString("N")[..6]}");
        return Directory.CreateDirectory(path).FullName;
    }

    private static GitInstallationLocator CreateCaptureGitLocator(string gitPath) =>
        new(new VersionControlConfig { GitExecutablePath = { Value = gitPath } });

    private static async Task<(EditorSettingsPage Page, Window Window)> OpenCaptureSettingsPageAsync(
        EditorSettingsPageViewModel viewModel,
        Func<bool> ready
    )
    {
        var page = new EditorSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 900,
            Height = 820,
        };
        window.Show();
        await HeadlessTestHelpers.WaitUntilAsync(
            ready,
            TimeSpan.FromSeconds(10),
            "The settings page did not reach the expected state."
        );
        HeadlessTestHelpers.Render(3);
        return (page, window);
    }

    private static void CaptureSettingsAtEnd(Window window, EditorSettingsPage page, string name)
    {
        ScrollViewer scroll = page.GetVisualDescendants().OfType<ScrollViewer>().First();
        scroll.ScrollToEnd();
        HeadlessTestHelpers.Render(5);
        ThemeCaptureTests.Capture(window, name);
    }

    private static async Task<(
        FakeBeutlApi Api,
        SharedMediaFolderService Service,
        GlobalConfiguration Configuration,
        string DefaultRoot,
        string Footage,
        string Work
    )> CreateSettingsCaptureContextAsync(string prefix, bool withRepositories)
    {
        string work = CreateCaptureWork(prefix);
        FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
        string defaultRoot = Directory.CreateDirectory(Path.Combine(work, "media")).FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip");
        var configuration = new GlobalConfiguration();
        if (withRepositories)
        {
            using var gitEnvironment = new IsolatedGitEnvironment();
            string gitPath = GitTestSupport.FindGitOrIgnore();
            string clips = Directory.CreateDirectory(Path.Combine(work, "clips")).FullName;
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(
                gitPath,
                clips,
                $"https://beutl.example/api/v3/git/{Guid.NewGuid():D}.git"
            );
            await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath,
                clips,
                "existing.png",
                "existing\n",
                "initial"
            );
            await SharedMediaRepositoryServiceTests.SetUpstreamAsync(gitPath, clips);
            configuration.EditorConfig.SharedMediaFolders["clips"] = clips;
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                CreateCaptureGitLocator(gitPath),
                defaultRoot
            );
            await service.RefreshRemotesAsync(CancellationToken.None);
            return (api, service, configuration, defaultRoot, footage, work);
        }

        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        return (
            api,
            new SharedMediaFolderService(configuration.EditorConfig, installation: null, defaultRoot),
            configuration,
            defaultRoot,
            footage,
            work
        );
    }

    private static async Task CaptureSettingsListAndMenuAsync()
    {
        (
            FakeBeutlApi api,
            SharedMediaFolderService service,
            GlobalConfiguration configuration,
            string defaultRoot,
            string footage,
            string work
        ) = await CreateSettingsCaptureContextAsync("sl", withRepositories: true);
        try
        {
            using var serviceScope = service;
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications: null
            );
            GitRepositorySummary bRoll = CaptureRepository("b-roll");
            GitRepositorySummary interviews = CaptureRepository("interviews");
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([bRoll, interviews]);
            };
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(viewModel, () =>
                Volatile.Read(ref listCalls) == 1
                && viewModel.HostedListState.Value is HostedListState.Idle
                && viewModel.HostedMediaFolderRows.Count == 2
            );
            try
            {
                Assert.Multiple(() =>
                {
                    Assert.That(
                        viewModel.SharedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "clips", "footage" })
                    );
                    Assert.That(
                        viewModel.SharedMediaFolderRows[0].RepositoryText,
                        Is.EqualTo(SettingsStrings.SharedMediaFolder_SyncedWithHostedGit)
                    );
                    Assert.That(
                        viewModel.HostedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "b-roll", "interviews" })
                    );
                });
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-list.png");

                OptionsDisplayItem hostedRow = page.GetVisualDescendants()
                    .OfType<OptionsDisplayItem>()
                    .Single(row => row.DataContext is HostedMediaFolderRowViewModel item && item.Name == "b-roll");
                hostedRow.BringIntoView();
                HeadlessTestHelpers.Render(3);
                DropDownButton button = hostedRow
                    .ActionButton!.GetVisualDescendants()
                    .OfType<DropDownButton>()
                    .Single(item => item.Flyout is FAMenuFlyout);
                var menu = (FAMenuFlyout)button.Flyout!;
                menu.ShowAt(button);
                HeadlessTestHelpers.Render(5);
                Assert.Multiple(() =>
                {
                    Assert.That(menu.IsOpen, Is.True, "The hosted download menu did not open.");
                    Assert.That(
                        menu.Items.OfType<FAMenuFlyoutItem>().First().Text,
                        Is.EqualTo(Strings.SharedMediaFolder_DownloadTo)
                    );
                    Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().Any(item => item.Tag is string), Is.True);
                });
                ThemeCaptureTests.Capture(window, "shared-media-folder-settings-menu.png");
                menu.Hide();
                HeadlessTestHelpers.Render(3);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            await api.DisposeAsync();
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureSettingsDownloadingAsync()
    {
        (
            FakeBeutlApi api,
            SharedMediaFolderService service,
            GlobalConfiguration configuration,
            string defaultRoot,
            string footage,
            string work
        ) = await CreateSettingsCaptureContextAsync("sdl", withRepositories: true);
        try
        {
            using var serviceScope = service;
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications: null
            );
            GitRepositorySummary bRoll = CaptureRepository("b-roll");
            GitRepositorySummary interviews = CaptureRepository("interviews");
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([bRoll, interviews]);
            };
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(viewModel, () =>
                Volatile.Read(ref listCalls) == 1
                && viewModel.HostedListState.Value is HostedListState.Idle
                && viewModel.HostedMediaFolderRows.Count == 2
            );
            try
            {
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                string destination = Path.Combine(defaultRoot, "b-roll");
                Task<SharedMediaCloneResult> download = service.CloneWithOverrideAsync(
                    "b-roll",
                    bRoll.Url,
                    destination,
                    api.Application,
                    async (_, _, target, progress, _, cancellationToken) =>
                    {
                        progress.Report("Receiving objects:  42% (42/100), 12.00 MiB | 2.00 MiB/s");
                        await gate.Task.WaitAsync(cancellationToken);
                        Directory.CreateDirectory(target);
                        return new SharedMediaCloneResult.Cloned(target);
                    },
                    CancellationToken.None
                );
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        viewModel.HostedMediaFolderRows.Any(row =>
                            row.Name == "b-roll" && row.IsDownloading && row.Percentage == 42
                        ),
                    TimeSpan.FromSeconds(10),
                    "The hosted row did not show 42% progress."
                );
                Assert.That(
                    viewModel.HostedMediaFolderRows.Single(row => row.Name == "b-roll").ProgressText,
                    Does.StartWith("Receiving objects")
                );
                // The bar animates its value in real time, which frame ticks alone do not advance.
                await Task.Delay(TimeSpan.FromSeconds(1));
                HeadlessTestHelpers.Render(3);
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-downloading.png");
                gate.SetResult();
                await download.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            await api.DisposeAsync();
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureSettingsFailedAsync()
    {
        (
            FakeBeutlApi api,
            SharedMediaFolderService service,
            GlobalConfiguration configuration,
            string defaultRoot,
            string footage,
            string work
        ) = await CreateSettingsCaptureContextAsync("sf", withRepositories: true);
        try
        {
            using var serviceScope = service;
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications: null
            );
            GitRepositorySummary bRoll = CaptureRepository("b-roll");
            GitRepositorySummary interviews = CaptureRepository("interviews");
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([bRoll, interviews]);
            };
            viewModel.CloneHostedMediaFolderForTesting = (_, _, _, _, _) =>
                Task.FromResult<SharedMediaCloneResult>(
                    new SharedMediaCloneResult.Failed("The remote repository could not be reached.")
                );
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(viewModel, () =>
                Volatile.Read(ref listCalls) == 1
                && viewModel.HostedListState.Value is HostedListState.Idle
                && viewModel.HostedMediaFolderRows.Count == 2
            );
            try
            {
                await viewModel.DownloadAsync(
                    viewModel.HostedMediaFolderRows.Single(row => row.Name == "b-roll"),
                    Path.Combine(defaultRoot, "b-roll")
                );
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        viewModel.HostedMediaFolderRows.Any(row => row.Name == "b-roll" && row.FailureText is not null),
                    TimeSpan.FromSeconds(10),
                    "The hosted row did not show the failure."
                );
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-failed.png");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            await api.DisposeAsync();
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureSettingsMissingCanDownloadAsync()
    {
        await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
        string work = CreateCaptureWork("sm");
        try
        {
            string defaultRoot = Directory.CreateDirectory(Path.Combine(work, "media")).FullName;
            string missingFootage = Path.Combine(work, "missing", "footage");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = missingFootage;
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                installation: null,
                defaultRoot
            );
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications: null
            );
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([CaptureRepository("footage")]);
            };
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(viewModel, () =>
                Volatile.Read(ref listCalls) == 1
                && viewModel.HostedListState.Value is HostedListState.Idle
                && viewModel.SharedMediaFolderRows.Any(row => row.Name == "footage" && row.CanDownload)
            );
            try
            {
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-missing-can-download.png");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureSettingsLoadingAsync()
    {
        await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
        string work = CreateCaptureWork("slo");
        try
        {
            string defaultRoot = Directory.CreateDirectory(Path.Combine(work, "media")).FullName;
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                installation: null,
                defaultRoot
            );
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications: null
            );
            var gate = new TaskCompletionSource<IReadOnlyList<GitRepositorySummary>>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            viewModel.ListHostedMediaFoldersForTesting = async (cancellationToken, _) =>
                await gate.Task.WaitAsync(cancellationToken);
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(viewModel, () =>
                viewModel.IsHostedListLoadingRowVisible.Value
            );
            try
            {
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-loading.png");
                gate.SetResult([CaptureRepository("b-roll")]);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Count == 1,
                    TimeSpan.FromSeconds(10),
                    "The hosted list did not finish loading."
                );
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureSettingsListFailedAsync()
    {
        await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
        string work = CreateCaptureWork("slf");
        try
        {
            string defaultRoot = Directory.CreateDirectory(Path.Combine(work, "media")).FullName;
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                installation: null,
                defaultRoot
            );
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications: null
            );
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                throw new InvalidOperationException("offline");
            };
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(viewModel, () =>
                Volatile.Read(ref listCalls) == 1 && viewModel.IsHostedListFailed.Value
            );
            try
            {
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.HostedListFailureMessage.Value, Is.EqualTo(Strings.HostedGit_RequestFailed));
                    Assert.That(viewModel.HostedListState.Value, Is.TypeOf<HostedListState.Failed>());
                });
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-list-failed.png");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureFileBrowserMenuAsync()
    {
        await TestReset.ResetShellAsync();
        string work = CreateCaptureWork("br");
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
            var window = new Window
            {
                Content = view,
                Width = 520,
                Height = 420,
            };
            try
            {
                viewModel.ViewMode.Value = FileBrowserViewMode.List;
                viewModel.RootPath.Value = work;
                window.Show();
                HeadlessTestHelpers.Render(3);
                FileSystemItemViewModel item = viewModel.Items.Single(entry => entry.FullPath == folder);
                Border border = view.GetVisualDescendants()
                    .OfType<Border>()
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
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureFolderNoticeAndMissingMediaTabAsync()
    {
        await TestReset.ResetShellAsync();
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = CreateCaptureWork("no");
        try
        {
            const string ListedRemote = "https://user:token@github.com/example-studio/footage.git";
            const string Remote = "https://github.com/example-studio/footage.git";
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
                listedRemote: ListedRemote
            );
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
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                    {
                        HeadlessTestHelpers.Render();
                        return view
                            .NotificationPanel.Children.OfType<FAInfoBar>()
                            .Any(bar => bar.Title == Strings.SharedMediaFolder && bar.Opacity > 0.99);
                    },
                    message: "The shared media folder notice did not show."
                );
                await Task.Delay(300);
                HeadlessTestHelpers.Render(5);
                FAInfoBar notice = view
                    .NotificationPanel.Children.OfType<FAInfoBar>()
                    .Single(bar => bar.Title == Strings.SharedMediaFolder);
                Assert.Multiple(() =>
                {
                    Assert.That(notice.Message, Does.Contain(Remote));
                    Assert.That(notice.Message, Does.Not.Contain("token"));
                    Assert.That(notice.ActionButton, Is.InstanceOf<Panel>());
                    Control[] actions = ((Panel)notice.ActionButton!).Children.OfType<Control>().ToArray();
                    Assert.That(
                        actions.Any(control =>
                            Equals((control as ContentControl)?.Content, MissingMediaStrings.CloneFolder)
                        ),
                        Is.True
                    );
                    Assert.That(
                        actions.Any(control =>
                            Equals((control as ContentControl)?.Content, MissingMediaStrings.ChooseFolder)
                        ),
                        Is.True
                    );
                });
                ThemeCaptureTests.Capture(window, "shared-media-folder-notice.png");

                DropDownButton downloadButton = ((Panel)notice.ActionButton!)
                    .Children.OfType<DropDownButton>()
                    .Single(button => Equals(button.Content, MissingMediaStrings.CloneFolder));
                Button chooseButton = ((Panel)notice.ActionButton!)
                    .Children.OfType<Button>()
                    .Single(button => Equals(button.Content, MissingMediaStrings.ChooseFolder));
                Assert.Multiple(() =>
                {
                    Assert.That(downloadButton.IsEffectivelyVisible, Is.True);
                    Assert.That(chooseButton.IsEffectivelyVisible, Is.True);
                    Assert.That(downloadButton.Bounds.Height, Is.GreaterThan(0));
                    Assert.That(chooseButton.Bounds.Height, Is.GreaterThan(0));
                    Assert.That(
                        downloadButton.Bounds.Height,
                        Is.EqualTo(chooseButton.Bounds.Height),
                        $"Notice download={downloadButton.Bounds.Height:0.##}, choose={chooseButton.Bounds.Height:0.##}"
                    );
                });
                var noticeMenu = (FAMenuFlyout)downloadButton.Flyout!;
                noticeMenu.ShowAt(downloadButton);
                HeadlessTestHelpers.Render(5);
                Assert.Multiple(() =>
                {
                    Assert.That(noticeMenu.IsOpen, Is.True, "The notice download menu did not open.");
                    Assert.That(
                        noticeMenu
                            .Items.OfType<FAMenuFlyoutItem>()
                            .Any(item =>
                                item.Tag is string || item.Text == Strings.SharedMediaFolder_DownloadElsewhere
                            ),
                        Is.True
                    );
                });
                ThemeCaptureTests.Capture(window, "shared-media-folder-notice-menu.png");
                noticeMenu.Hide();
                HeadlessTestHelpers.Render(3);

                using var missing = new MissingMediaViewModel(fixture.Editor);
                var missingView = new MissingMediaView { DataContext = missing };
                missingWindow = new Window
                {
                    Content = missingView,
                    Width = 360,
                    Height = 560,
                };
                missingWindow.Show();
                HeadlessTestHelpers.Render(5);
                Border folderRow = missingView
                    .GetVisualDescendants()
                    .OfType<Border>()
                    .Single(border => border.Name == "MissingMediaFolderRow");
                DropDownButton cloneButton = folderRow
                    .GetVisualDescendants()
                    .OfType<DropDownButton>()
                    .Single(button => button.Name == "CloneFolderButton");
                Assert.That(cloneButton.IsEffectivelyVisible, Is.True, "The Clone action did not show.");
                TextBlock remoteText = folderRow
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(text => text.Name == "MissingMediaFolderRemote");
                Assert.Multiple(() =>
                {
                    Assert.That(remoteText.IsEffectivelyVisible, Is.True);
                    Assert.That(remoteText.Text, Does.Contain(Remote));
                    Assert.That(remoteText.Text, Does.Not.Contain("token"));
                });
                ThemeCaptureTests.Capture(missingWindow, "shared-media-folder-missing-media-tab.png");

                // Room for the destination paths, which are longer than the tab's default width.
                missingWindow.Width = 640;
                HeadlessTestHelpers.Render(3);
                var missingMenu = (FAMenuFlyout)cloneButton.Flyout!;
                missingMenu.ShowAt(cloneButton);
                HeadlessTestHelpers.Render(5);
                Assert.Multiple(() =>
                {
                    Assert.That(missingMenu.IsOpen, Is.True, "The Missing Media download menu did not open.");
                    Assert.That(missingMenu.Items.OfType<FAMenuFlyoutItem>().Any(item => item.Tag is string), Is.True);
                });
                ThemeCaptureTests.Capture(missingWindow, "shared-media-folder-missing-media-menu.png");
                missingMenu.Hide();
                HeadlessTestHelpers.Render(3);
            }
            finally
            {
                missingWindow?.Close();
                if (TestShell.Editor.Window == window)
                    TestShell.Editor.Window = null;
                view.DataContext = null;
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
            useLfsWhenAvailable: false
        );
        string work = CreateCaptureWork("mm");
        try
        {
            const string listed = "https://beutl.example/api/v3/git/1234.git";
            string origin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                git.GitPath,
                Path.Combine(work, "origin.git")
            );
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
                keepFolder: true
            );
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
                string expected = string.Format(MissingMediaStrings.RemoteMismatch, "footage", thisComputer, listed);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                    {
                        HeadlessTestHelpers.Render();
                        return view
                            .NotificationPanel.Children.OfType<FAInfoBar>()
                            .Any(bar =>
                                bar.Title == Strings.SharedMediaFolder && bar.Message == expected && bar.Opacity > 0.99
                            );
                    },
                    message: "The remote mismatch warning did not show."
                );
                await Task.Delay(300);
                HeadlessTestHelpers.Render(5);
                ThemeCaptureTests.Capture(window, "shared-media-folder-remote-mismatch.png");
            }
            finally
            {
                if (TestShell.Editor.Window == window)
                    TestShell.Editor.Window = null;
                view.DataContext = null;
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
        return new GitRepositorySummary(id, name, $"https://beutl.example/api/v3/git/{id}.git", timestamp, timestamp)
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
