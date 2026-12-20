using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Api.Clients;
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

    [AvaloniaTest]
    public async Task Hosted_media_folder_candidates_are_filtered_and_sorted()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-clone-list-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            Directory.CreateDirectory(Path.Combine(defaultRoot, "stock"));
            File.WriteAllText(Path.Combine(defaultRoot, "stock", "clip.png"), "clip");
            Directory.CreateDirectory(Path.Combine(defaultRoot, "empty"));
            string clips = Path.Combine(work, "clips");
            string linkedId = Guid.NewGuid().ToString("D");
            string linkedRemote = $"https://beutl.example/api/v3/git/{linkedId}.git";
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, clips, linkedRemote);
            string gone = Path.Combine(work, "gone");
            string goneId = Guid.NewGuid().ToString("D");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(
                gitPath, gone, $"https://beutl.example/api/v3/git/{goneId}.git");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["clips"] = clips;
            configuration.EditorConfig.SharedMediaFolders["gone"] = gone;
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig, CreateLocator(gitPath), defaultRoot);
            await service.RefreshRemotesAsync(CancellationToken.None);
            // Deleted after its remote was learned: the remote outlives the folder until the next refresh.
            Directory.Delete(gone, recursive: true);
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications: null);
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, user) =>
            {
                listCalls++;
                Assert.That(user, Is.SameAs(api.Application.AuthenticatedUser.Value));
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>(
                [
                    Repository(Guid.NewGuid().ToString("D"), "footage"),
                    Repository(linkedId, "linked"),
                    Repository(Guid.NewGuid().ToString("D"), "stock"),
                    Repository(Guid.NewGuid().ToString("D"), "Intro", GitRepositoryKinds.Project),
                    Repository(Guid.NewGuid().ToString("D"), "bad/name"),
                    Repository(Guid.NewGuid().ToString("D"), "Zebra"),
                    Repository(Guid.NewGuid().ToString("D"), "alpha"),
                    Repository(Guid.NewGuid().ToString("D"), "empty"),
                    Repository(goneId, "gone"),
                ]);
            };

            HostedMediaFolderListResult result = await viewModel.LoadHostedMediaFoldersAsync(CancellationToken.None);

            Assert.That(result, Is.TypeOf<HostedMediaFolderListResult.Loaded>());
            var loaded = (HostedMediaFolderListResult.Loaded)result;
            Assert.Multiple(() =>
            {
                Assert.That(service.Current.GetRemote("clips"), Is.EqualTo(linkedRemote));
                Assert.That(service.Current.GetRemote("gone"), Is.Not.Null);
                Assert.That(Directory.Exists(service.Current.GetLocation("stock")), Is.True);
                Assert.That(listCalls, Is.EqualTo(1));
                Assert.That(loaded.Candidates.Select(repository => repository.Name),
                    Is.EqualTo(new[] { "alpha", "empty", "footage", "gone", "Zebra" }));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Load_hosted_media_folders_reports_signed_out_without_listing()
    {
        await using FakeBeutlApi api = FakeBeutlApi.CreateSignedOut();
        var configuration = new GlobalConfiguration();
        using var service = new SharedMediaFolderService(configuration.EditorConfig);
        using var viewModel = new EditorSettingsPageViewModel(
            configuration, service, api.Application, requestIdentity: null, notifications: null);
        int listCalls = 0;
        viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
        {
            listCalls++;
            return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([]);
        };

        HostedMediaFolderListResult result = await viewModel.LoadHostedMediaFoldersAsync(CancellationToken.None);

        using var withoutApi = new EditorSettingsPageViewModel(
            configuration, service, api: null, requestIdentity: null, notifications: null);
        HostedMediaFolderListResult noApiResult = await withoutApi.LoadHostedMediaFoldersAsync(CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<HostedMediaFolderListResult.SignedOut>());
            Assert.That(noApiResult, Is.TypeOf<HostedMediaFolderListResult.SignedOut>());
            Assert.That(listCalls, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task Choosing_a_repository_clones_registers_it_and_ignores_a_second_click()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-clone-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            string destination = Path.Combine(defaultRoot, "footage");
            var configuration = new GlobalConfiguration();
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig, installation: null, defaultRoot);
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications);
            GitRepositorySummary footage = Repository(Guid.NewGuid().ToString("D"), "footage");
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
                Task.FromResult<IReadOnlyList<GitRepositorySummary>>([footage]);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int cloneCalls = 0;
            string? clonedName = null;
            string? clonedUrl = null;
            viewModel.CloneHostedMediaFolderForTesting = async (name, url, _, ct) =>
            {
                Interlocked.Increment(ref cloneCalls);
                clonedName = name;
                clonedUrl = url;
                Directory.CreateDirectory(destination);
                await gate.Task.WaitAsync(ct);
                return new SharedMediaCloneResult.Cloned(destination);
            };
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 900, Height = 900 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                FAMenuFlyout menu = OpenCloneMenu(page);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => menu.Items.OfType<FAMenuFlyoutItem>().Any(item => item.Text == "footage"),
                    message: "The hosted media folder did not appear in the clone menu.");
                FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(candidate => candidate.Text == "footage");
                item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));

                await HeadlessTestHelpers.WaitUntilAsync(() => Volatile.Read(ref cloneCalls) == 1);
                string cloningText = string.Format(SettingsStrings.SharedMediaFolder_Cloning, "footage");
                Assert.Multiple(() =>
                {
                    Assert.That(clonedName, Is.EqualTo("footage"));
                    Assert.That(clonedUrl, Is.EqualTo(footage.Url));
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                    Assert.That(notifications.All.Single().Message, Is.EqualTo(cloningText));
                    Assert.That(notifications.All.Single().Type, Is.EqualTo(NotificationType.Information));
                });

                item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(Volatile.Read(ref cloneCalls), Is.EqualTo(1));
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                });

                gate.SetResult();
                string clonedText = string.Format(
                    SettingsStrings.SharedMediaFolder_Cloned, "footage", destination);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(notification => notification.Message == clonedText),
                    message: "The cloned notice was not shown.");
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.SharedMediaFolderRows.Any(row => row.Name == "footage"),
                    message: "The cloned folder row did not appear.");
                HeadlessTestHelpers.Render(3);
                Notification clonedNotice = notifications.All.Single(
                    notification => notification.Message == clonedText);
                OptionsDisplayItem row = Row(page, "footage");
                Assert.Multiple(() =>
                {
                    Assert.That(clonedNotice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                    Assert.That(clonedNotice.Type, Is.EqualTo(NotificationType.Success));
                    Assert.That(notifications.All, Has.Count.EqualTo(2));
                    Assert.That(configuration.EditorConfig.SharedMediaFolders["footage"], Is.EqualTo(destination));
                    Assert.That(viewModel.SharedMediaFolderRows.Single().Location, Is.EqualTo(destination));
                    Assert.That(row.Description, Is.EqualTo(destination));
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
    public async Task A_failed_clone_shows_the_failure_notice_and_adds_no_settings_entry()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-clone-failed-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            var configuration = new GlobalConfiguration();
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig, installation: null, defaultRoot);
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications);
            GitRepositorySummary footage = Repository(Guid.NewGuid().ToString("D"), "footage");
            const string reason = "offline";
            viewModel.CloneHostedMediaFolderForTesting = (_, _, _, _) =>
                Task.FromResult<SharedMediaCloneResult>(new SharedMediaCloneResult.Failed(reason));

            await viewModel.CloneHostedMediaFolderAsync(footage);

            viewModel.CloneHostedMediaFolderForTesting = (_, _, _, _) =>
                Task.FromException<SharedMediaCloneResult>(new InvalidOperationException("disk full"));
            await viewModel.CloneHostedMediaFolderAsync(footage);

            string failedText = string.Format(
                SettingsStrings.SharedMediaFolder_CloneFailed, "footage", reason);
            string exceptionText = string.Format(
                SettingsStrings.SharedMediaFolder_CloneFailed, "footage", "disk full");
            Notification failedNotice = notifications.All.Single(notification => notification.Message == failedText);
            Notification exceptionNotice = notifications.All.Single(
                notification => notification.Message == exceptionText);
            Assert.Multiple(() =>
            {
                Assert.That(notifications.All, Has.Count.EqualTo(4));
                Assert.That(failedNotice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                Assert.That(failedNotice.Type, Is.EqualTo(NotificationType.Error));
                Assert.That(exceptionNotice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                Assert.That(exceptionNotice.Type, Is.EqualTo(NotificationType.Error));
                Assert.That(configuration.EditorConfig.SharedMediaFolders.ContainsKey("footage"), Is.False);
                Assert.That(viewModel.SharedMediaFolderRows, Is.Empty);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Clone_flyout_shows_candidate_items_and_the_sign_in_item_when_signed_out()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-clone-flyout-").FullName;
        try
        {
            await using (FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync())
            {
                string defaultRoot = Path.Combine(work, "signed-in");
                var configuration = new GlobalConfiguration();
                using var service = new SharedMediaFolderService(
                    configuration.EditorConfig, installation: null, defaultRoot);
                using var viewModel = new EditorSettingsPageViewModel(
                    configuration, service, api.Application, requestIdentity: null, notifications: null);
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                GitRepositorySummary footage = Repository(Guid.NewGuid().ToString("D"), "footage");
                GitRepositorySummary zebra = Repository(Guid.NewGuid().ToString("D"), "Zebra");
                viewModel.ListHostedMediaFoldersForTesting = async (_, _) =>
                {
                    await gate.Task;
                    return new GitRepositorySummary[] { zebra, footage };
                };
                var page = new EditorSettingsPage { DataContext = viewModel };
                var window = new Window { Content = page, Width = 900, Height = 900 };
                try
                {
                    window.Show();
                    HeadlessTestHelpers.Render(3);
                    FAMenuFlyout menu = OpenCloneMenu(page);
                    HeadlessTestHelpers.Render(3);
                    FAMenuFlyoutItem[] loading = menu.Items.OfType<FAMenuFlyoutItem>().ToArray();
                    Assert.Multiple(() =>
                    {
                        Assert.That(loading, Has.Length.EqualTo(1));
                        Assert.That(loading[0].Text, Is.EqualTo(SettingsStrings.SharedMediaFolder_Loading));
                        Assert.That(loading[0].IsEnabled, Is.False);
                    });

                    gate.SetResult();
                    await HeadlessTestHelpers.WaitUntilAsync(
                        () => menu.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text)
                            .SequenceEqual(new[] { "footage", "Zebra" }),
                        message: "The clone menu did not show the hosted media folders.");
                    FAMenuFlyoutItem[] items = menu.Items.OfType<FAMenuFlyoutItem>().ToArray();
                    Assert.That(items.All(item => item.IsEnabled), Is.True);
                    menu.Hide();
                }
                finally
                {
                    window.Close();
                }
            }

            await using (FakeBeutlApi api = FakeBeutlApi.CreateSignedOut())
            {
                string defaultRoot = Path.Combine(work, "signed-out");
                var configuration = new GlobalConfiguration();
                using var service = new SharedMediaFolderService(
                    configuration.EditorConfig, installation: null, defaultRoot);
                using var viewModel = new EditorSettingsPageViewModel(
                    configuration, service, api.Application, requestIdentity: null, notifications: null);
                int listCalls = 0;
                viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
                {
                    listCalls++;
                    return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([]);
                };
                var page = new EditorSettingsPage { DataContext = viewModel };
                var window = new Window { Content = page, Width = 900, Height = 900 };
                try
                {
                    window.Show();
                    HeadlessTestHelpers.Render(3);
                    FAMenuFlyout menu = OpenCloneMenu(page);
                    await HeadlessTestHelpers.WaitUntilAsync(
                        () => menu.Items.OfType<FAMenuFlyoutItem>().Any(
                            item => item.Text == SettingsStrings.SharedMediaFolder_CloneSignIn),
                        message: "The clone menu did not show the sign-in item.");
                    FAMenuFlyoutItem[] items = menu.Items.OfType<FAMenuFlyoutItem>().ToArray();
                    Assert.Multiple(() =>
                    {
                        Assert.That(items, Has.Length.EqualTo(1));
                        Assert.That(items[0].Text, Is.EqualTo(SettingsStrings.SharedMediaFolder_CloneSignIn));
                        Assert.That(items[0].IsEnabled, Is.False);
                        Assert.That(listCalls, Is.Zero);
                    });
                    menu.Hide();
                }
                finally
                {
                    window.Close();
                }
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static GitRepositorySummary Repository(string id, string name, string kind = GitRepositoryKinds.Media)
    {
        var timestamp = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        return new GitRepositorySummary(
            id, name, $"https://beutl.example/api/v3/git/{id}.git", timestamp, timestamp)
        {
            Kind = kind,
        };
    }

    private static FAMenuFlyout OpenCloneMenu(EditorSettingsPage page)
    {
        Button button = page.GetVisualDescendants().OfType<Button>()
            .Single(item => item.Name == "CloneSharedMediaFolderButton");
        button.BringIntoView();
        HeadlessTestHelpers.Render(3);
        var menu = (FAMenuFlyout)button.Flyout!;
        menu.ShowAt(button);
        HeadlessTestHelpers.Render(3);
        return menu;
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
