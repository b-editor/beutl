using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Moq;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SharedMediaFolderSettingsTests
{
    [AvaloniaTest]
    public void Settings_section_lists_folders_marks_a_missing_one_and_follows_the_setting()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-list-").FullName;
        try
        {
            string existing = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            string missing = Path.Combine(work, "archive");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = existing;
            configuration.EditorConfig.SharedMediaFolders["archive"] = missing;
            using var viewModel = new EditorSettingsPageViewModel(configuration);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 900 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);

                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.SharedMediaFolderRows.Select(row => row.Name), Is.EqualTo(new[] { "footage", "archive" }));
                    Assert.That(viewModel.SharedMediaFolderRows[0].IsMissing, Is.False);
                    Assert.That(viewModel.SharedMediaFolderRows[1].IsMissing, Is.True);
                });
                OptionsDisplayItem[] rows = page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                    .Where(row => row.DataContext is SharedMediaFolderRowViewModel)
                    .ToArray();
                Assert.That(rows, Has.Length.EqualTo(2));
                OptionsDisplayItem footageRow = rows.Single(row => ((SharedMediaFolderRowViewModel)row.DataContext!).Name == "footage");
                OptionsDisplayItem archiveRow = rows.Single(row => ((SharedMediaFolderRowViewModel)row.DataContext!).Name == "archive");
                Assert.Multiple(() =>
                {
                    Assert.That(footageRow.Description, Is.EqualTo(existing));
                    Assert.That(archiveRow.Description, Is.EqualTo(missing));
                    Assert.That(archiveRow.GetVisualDescendants().OfType<TextBlock>()
                        .Single(text => text.Text == SettingsStrings.SharedMediaFolder_NotOnThisComputer)
                        .IsEffectivelyVisible, Is.True);
                    Assert.That(footageRow.GetVisualDescendants().OfType<TextBlock>()
                        .Single(text => text.Text == SettingsStrings.SharedMediaFolder_NotOnThisComputer)
                        .IsEffectivelyVisible, Is.False);
                });

                string external = Directory.CreateDirectory(Path.Combine(work, "external")).FullName;
                configuration.EditorConfig.SharedMediaFolders["external"] = external;
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.SharedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "footage", "archive", "external" }));
                    Assert.That(viewModel.SharedMediaFolderRows[2].IsMissing, Is.False);
                    Assert.That(page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                        .Count(row => row.DataContext is SharedMediaFolderRowViewModel), Is.EqualTo(3));
                });

                configuration.EditorConfig.SharedMediaFolders.Remove("archive");
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.SharedMediaFolderRows.Select(row => row.Name), Is.EqualTo(new[] { "footage", "external" }));
                    Assert.That(page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                        .Count(row => row.DataContext is SharedMediaFolderRowViewModel), Is.EqualTo(2));
                });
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

    [AvaloniaTest]
    public async Task Settings_section_adds_through_the_picker_changes_location_and_removes()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-edit-").FullName;
        try
        {
            string footageA = Directory.CreateDirectory(Path.Combine(work, "first", "footage")).FullName;
            string footageB = Directory.CreateDirectory(Path.Combine(work, "second", "footage")).FullName;
            string movedArchive = Directory.CreateDirectory(Path.Combine(work, "archive-here")).FullName;
            string missingArchive = Path.Combine(work, "archive-missing");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["archive"] = missingArchive;
            using var viewModel = new EditorSettingsPageViewModel(configuration);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 900 };
            string picked = footageA;
            int picks = 0;
            var folder = new Mock<IStorageFolder>();
            folder.Setup(item => item.Path).Returns(() => new Uri(picked));
            var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
            storage.Setup(provider => provider.OpenFolderPickerAsync(It.IsAny<FolderPickerOpenOptions>()))
                .ReturnsAsync(() =>
                {
                    picks++;
                    return new[] { folder.Object };
                });
            TestStorageProviderFactory.SetProvider(window, storage.Object);
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);

                Button addFolder = page.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "AddSharedMediaFolderButton");
                addFolder.BringIntoView();
                HeadlessTestHelpers.Render(3);
                addFolder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => configuration.EditorConfig.SharedMediaFolders.ContainsKey("footage"));
                Assert.That(configuration.EditorConfig.SharedMediaFolders["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(footageA)));

                picked = footageB;
                addFolder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => configuration.EditorConfig.SharedMediaFolders.ContainsKey("footage 2"));
                Assert.That(configuration.EditorConfig.SharedMediaFolders["footage 2"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(footageB)));

                picked = footageA;
                addFolder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(() => picks == 3);
                Assert.Multiple(() =>
                {
                    Assert.That(configuration.EditorConfig.SharedMediaFolders.Keys,
                        Is.EquivalentTo(new[] { "archive", "footage", "footage 2" }));
                    Assert.That(configuration.EditorConfig.SharedMediaFolders["footage"],
                        Is.EqualTo(Path.TrimEndingDirectorySeparator(footageA)));
                });

                picked = movedArchive;
                OptionsDisplayItem archiveRow = Row(page, "archive");
                archiveRow.BringIntoView();
                HeadlessTestHelpers.Render(3);
                Button more = MoreButton(archiveRow);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem change = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_ChangeLocation);
                change.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    configuration.EditorConfig.SharedMediaFolders.TryGetValue("archive", out string? location)
                    && location == Path.TrimEndingDirectorySeparator(movedArchive));
                menu.Hide();
                HeadlessTestHelpers.Render(3);
                Assert.That(Row(page, "archive").Description, Is.EqualTo(Path.TrimEndingDirectorySeparator(movedArchive)));
                Assert.That(viewModel.SharedMediaFolderRows.Single(row => row.Name == "archive").IsMissing, Is.False);

                archiveRow = Row(page, "archive");
                more = MoreButton(archiveRow);
                menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem remove = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Remove);
                remove.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => !configuration.EditorConfig.SharedMediaFolders.ContainsKey("archive"));
                menu.Hide();
                HeadlessTestHelpers.Render(3);
                Assert.That(viewModel.SharedMediaFolderRows.Select(row => row.Name),
                    Is.EquivalentTo(new[] { "footage", "footage 2" }));

                storage.Verify(provider => provider.OpenFolderPickerAsync(
                    It.Is<FolderPickerOpenOptions>(options => !options.AllowMultiple)), Times.Exactly(4));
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

    [AvaloniaTest]
    public async Task Settings_row_shows_the_repository_line_for_a_folder_with_a_remote()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-remote-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            const string remote = "https://beutl.example/api/v3/git/1234.git";
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, remote);
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(configuration.EditorConfig, CreateLocator(gitPath));
            await service.RefreshRemotesAsync(CancellationToken.None);
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications: null);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 700 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);

                SharedMediaFolderRowViewModel row = viewModel.SharedMediaFolderRows.Single();
                string repositoryText = string.Format(SettingsStrings.SharedMediaFolder_Repository, remote);
                Assert.Multiple(() =>
                {
                    Assert.That(row.Remote, Is.EqualTo(remote));
                    Assert.That(row.HasRemote, Is.True);
                    Assert.That(row.RepositoryText, Is.EqualTo(repositoryText));
                    Assert.That(row.CanPublish, Is.False);
                    Assert.That(page.GetVisualDescendants().OfType<TextBlock>()
                        .Single(text => text.Text == repositoryText)
                        .IsEffectivelyVisible, Is.True);
                });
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

    [AvaloniaTest]
    public async Task Settings_publish_menu_item_is_shown_only_for_an_existing_folder_without_a_remote()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-menu-").FullName;
        try
        {
            const string remote = "https://beutl.example/api/v3/git/1234.git";
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            string synced = Path.Combine(work, "synced");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, synced, remote);
            string missing = Path.Combine(work, "archive");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            configuration.EditorConfig.SharedMediaFolders["synced"] = synced;
            configuration.EditorConfig.SharedMediaFolders["archive"] = missing;
            using var service = new SharedMediaFolderService(configuration.EditorConfig, CreateLocator(gitPath));
            await service.RefreshRemotesAsync(CancellationToken.None);
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api: null, requestIdentity: null, notifications: null);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 900 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);

                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.SharedMediaFolderRows.Single(row => row.Name == "footage").CanPublish, Is.True);
                    Assert.That(viewModel.SharedMediaFolderRows.Single(row => row.Name == "synced").CanPublish, Is.False);
                    Assert.That(viewModel.SharedMediaFolderRows.Single(row => row.Name == "archive").CanPublish, Is.False);
                });
                foreach ((string name, bool expected) in new[]
                {
                    ("footage", true),
                    ("synced", false),
                    ("archive", false),
                })
                {
                    OptionsDisplayItem row = Row(page, name);
                    Button more = MoreButton(row);
                    var menu = (FAMenuFlyout)more.Flyout!;
                    menu.ShowAt(more);
                    HeadlessTestHelpers.Render(3);
                    var items = menu.Items.OfType<FAMenuFlyoutItem>().ToArray();
                    FAMenuFlyoutItem changeLocation = items.Single(
                        item => item.Text == SettingsStrings.SharedMediaFolder_ChangeLocation);
                    FAMenuFlyoutItem publish = items.Single(
                        item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                    Assert.Multiple(() =>
                    {
                        Assert.That(publish.IsVisible, Is.EqualTo(expected), name);
                        Assert.That(Array.IndexOf(items, publish), Is.EqualTo(Array.IndexOf(items, changeLocation) + 1), name);
                    });
                    menu.Hide();
                    HeadlessTestHelpers.Render(3);
                }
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

    [AvaloniaTest]
    public async Task Settings_publish_click_shows_the_publishing_and_published_notices_and_ignores_a_second_click()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-publish-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string origin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath, Path.Combine(work, "origin.git"));
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip\n");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(configuration.EditorConfig, CreateLocator(gitPath));
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int connectCalls = 0;
            service.ConnectHostedRemoteForTesting = async (_, _, _, media, ct) =>
            {
                Interlocked.Increment(ref connectCalls);
                await gate.Task.WaitAsync(ct);
                await media.SetRemoteAsync(GitRemoteUrl.Parse(origin), ct);
            };
            using var notifications = new NotificationCapture();
            Func<CancellationToken, Task<GitIdentity?>> requestIdentity =
                _ => Task.FromResult<GitIdentity?>(
                    new GitIdentity("Shared Media Test", "shared-media@example.invalid"));
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity, notifications);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 700 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = Row(page, "footage");
                Button more = MoreButton(row);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem publish = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                HeadlessTestHelpers.Render(3);
                await HeadlessTestHelpers.WaitUntilAsync(() => Volatile.Read(ref connectCalls) == 1);
                string publishingText = string.Format(
                    SettingsStrings.SharedMediaFolder_Publishing, "footage");
                Assert.Multiple(() =>
                {
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                    Assert.That(notifications.All.Single().Message, Is.EqualTo(publishingText));
                    Assert.That(notifications.All.Single().Type, Is.EqualTo(NotificationType.Information));
                });

                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                publish = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(Volatile.Read(ref connectCalls), Is.EqualTo(1));
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                });

                gate.SetResult();
                string publishedText = string.Format(
                    SettingsStrings.SharedMediaFolder_Published, "footage", origin);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(item => item.Message == publishedText),
                    message: "The published notice was not shown.");
                Notification published = notifications.All.Single(item => item.Message == publishedText);
                Assert.Multiple(() =>
                {
                    Assert.That(published.Title, Is.EqualTo(Strings.SharedMediaFolder));
                    Assert.That(published.Type, Is.EqualTo(NotificationType.Success));
                    Assert.That(notifications.All, Has.Count.EqualTo(2));
                    Assert.That(service.Current.GetRemote("footage"), Is.EqualTo(origin));
                });
                menu.Hide();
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

    [AvaloniaTest]
    public async Task Settings_publish_click_shows_the_sign_in_notice_when_signed_out()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-signin-").FullName;
        try
        {
            await using FakeBeutlApi api = FakeBeutlApi.CreateSignedOut();
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(configuration.EditorConfig, CreateLocator(gitPath));
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 700 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = Row(page, "footage");
                Button more = MoreButton(row);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem publish = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                string expected = string.Format(SettingsStrings.SharedMediaFolder_PublishSignIn, "footage");
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(item => item.Message == expected),
                    message: "The sign-in notice was not shown.");
                Notification notice = notifications.All.Single(item => item.Message == expected);
                Assert.Multiple(() =>
                {
                    Assert.That(notice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                    Assert.That(notice.Type, Is.EqualTo(NotificationType.Error));
                    Assert.That(notifications.All, Has.Count.EqualTo(2));
                });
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

    [AvaloniaTest]
    public async Task Settings_publish_click_shows_the_warning_for_a_folder_inside_another_repository()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-inside-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string outer = Directory.CreateDirectory(Path.Combine(work, "outer")).FullName;
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, outer, origin: null);
            string footage = Directory.CreateDirectory(Path.Combine(outer, "footage")).FullName;
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(configuration.EditorConfig, CreateLocator(gitPath));
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 700 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = Row(page, "footage");
                Button more = MoreButton(row);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem publish = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                string expected = string.Format(
                    SettingsStrings.SharedMediaFolder_PublishInsideRepository, "footage");
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(item => item.Message == expected),
                    message: "The inside-repository warning was not shown.");
                Notification notice = notifications.All.Single(item => item.Message == expected);
                Assert.Multiple(() =>
                {
                    Assert.That(notice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                    Assert.That(notice.Type, Is.EqualTo(NotificationType.Warning));
                    Assert.That(notifications.All, Has.Count.EqualTo(2));
                });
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

    [AvaloniaTest]
    public async Task Settings_publish_click_shows_the_failure_notice_with_the_reason()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-failed-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string name = new('f', 81);
            string footage = Directory.CreateDirectory(Path.Combine(work, name)).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip\n");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders[name] = footage;
            using var service = new SharedMediaFolderService(configuration.EditorConfig, CreateLocator(gitPath));
            using var notifications = new NotificationCapture();
            Func<CancellationToken, Task<GitIdentity?>> requestIdentity =
                _ => Task.FromResult<GitIdentity?>(
                    new GitIdentity("Shared Media Test", "shared-media@example.invalid"));
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity, notifications);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 700 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = Row(page, name);
                Button more = MoreButton(row);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem publish = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                string expected = string.Format(
                    SettingsStrings.SharedMediaFolder_PublishFailed,
                    name,
                    Strings.HostedGit_InvalidRepositoryName);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(item => item.Message == expected),
                    message: "The publish failure notice was not shown.");
                Notification notice = notifications.All.Single(item => item.Message == expected);
                Assert.Multiple(() =>
                {
                    Assert.That(notice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                    Assert.That(notice.Type, Is.EqualTo(NotificationType.Error));
                    Assert.That(notifications.All, Has.Count.EqualTo(2));
                });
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

    [AvaloniaTest]
    public async Task Settings_publish_shows_no_result_notice_when_the_folder_already_has_a_remote()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-has-remote-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            const string remote = "https://beutl.example/api/v3/git/1234.git";
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, remote);
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(configuration.EditorConfig, CreateLocator(gitPath));
            await service.RefreshRemotesAsync(CancellationToken.None);
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications);

            await viewModel.PublishSharedMediaFolderAsync(viewModel.SharedMediaFolderRows.Single());

            string publishingText = string.Format(
                SettingsStrings.SharedMediaFolder_Publishing, "footage");
            Assert.Multiple(() =>
            {
                Assert.That(notifications.All, Has.Count.EqualTo(1));
                Assert.That(notifications.All.Single().Message, Is.EqualTo(publishingText));
                Assert.That(notifications.All.Single().Type, Is.EqualTo(NotificationType.Information));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static GitInstallationLocator CreateLocator(string gitPath)
        => new(new VersionControlConfig { GitExecutablePath = { Value = gitPath } });

    private static OptionsDisplayItem Row(EditorSettingsPage page, string name)
    {
        HeadlessTestHelpers.Render(3);
        return page.GetVisualDescendants().OfType<OptionsDisplayItem>()
            .Single(row => row.DataContext is SharedMediaFolderRowViewModel item && item.Name == name);
    }

    private static Button MoreButton(OptionsDisplayItem row)
    {
        row.BringIntoView();
        HeadlessTestHelpers.Render();
        return row.ActionButton!.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Flyout is FAMenuFlyout);
    }
}
