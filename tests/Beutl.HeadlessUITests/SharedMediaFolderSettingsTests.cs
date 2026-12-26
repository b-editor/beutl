using System.Reactive.Linq;
using Avalonia.Automation;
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
using FluentIcon = FluentIcons.Common.Icon;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;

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
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);

                Assert.Multiple(() =>
                {
                    Assert.That(
                        viewModel.SharedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "footage", "archive" })
                    );
                    Assert.That(viewModel.SharedMediaFolderRows[0].IsMissing, Is.False);
                    Assert.That(viewModel.SharedMediaFolderRows[1].IsMissing, Is.True);
                });
                OptionsDisplayItem[] rows = page.GetVisualDescendants()
                    .OfType<OptionsDisplayItem>()
                    .Where(row => row.DataContext is SharedMediaFolderRowViewModel)
                    .ToArray();
                Assert.That(rows, Has.Length.EqualTo(2));
                OptionsDisplayItem footageRow = rows.Single(row =>
                    ((SharedMediaFolderRowViewModel)row.DataContext!).Name == "footage"
                );
                OptionsDisplayItem archiveRow = rows.Single(row =>
                    ((SharedMediaFolderRowViewModel)row.DataContext!).Name == "archive"
                );
                Assert.Multiple(() =>
                {
                    Assert.That(footageRow.Description, Is.EqualTo(existing));
                    Assert.That(archiveRow.Description, Is.EqualTo(missing));
                    Assert.That(
                        archiveRow
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Single(text => text.Text == SettingsStrings.SharedMediaFolder_NotOnThisComputer)
                            .IsEffectivelyVisible,
                        Is.True
                    );
                    Assert.That(
                        footageRow
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Single(text => text.Text == SettingsStrings.SharedMediaFolder_NotOnThisComputer)
                            .IsEffectivelyVisible,
                        Is.False
                    );
                });

                string external = Directory.CreateDirectory(Path.Combine(work, "external")).FullName;
                configuration.EditorConfig.SharedMediaFolders["external"] = external;
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(
                        viewModel.SharedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "footage", "archive", "external" })
                    );
                    Assert.That(viewModel.SharedMediaFolderRows[2].IsMissing, Is.False);
                    Assert.That(
                        page.GetVisualDescendants()
                            .OfType<OptionsDisplayItem>()
                            .Count(row => row.DataContext is SharedMediaFolderRowViewModel),
                        Is.EqualTo(3)
                    );
                });

                configuration.EditorConfig.SharedMediaFolders.Remove("archive");
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(
                        viewModel.SharedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "footage", "external" })
                    );
                    Assert.That(
                        page.GetVisualDescendants()
                            .OfType<OptionsDisplayItem>()
                            .Count(row => row.DataContext is SharedMediaFolderRowViewModel),
                        Is.EqualTo(2)
                    );
                });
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
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            string picked = footageA;
            int picks = 0;
            var folder = new Mock<IStorageFolder>();
            folder.Setup(item => item.Path).Returns(() => new Uri(picked));
            var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
            storage
                .Setup(provider => provider.OpenFolderPickerAsync(It.IsAny<FolderPickerOpenOptions>()))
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

                Button addFolder = page.GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => button.Name == "AddSharedMediaFolderButton");
                addFolder.BringIntoView();
                HeadlessTestHelpers.Render(3);
                addFolder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    configuration.EditorConfig.SharedMediaFolders.ContainsKey("footage")
                );
                Assert.That(
                    configuration.EditorConfig.SharedMediaFolders["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(footageA))
                );

                picked = footageB;
                addFolder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    configuration.EditorConfig.SharedMediaFolders.ContainsKey("footage 2")
                );
                Assert.That(
                    configuration.EditorConfig.SharedMediaFolders["footage 2"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(footageB))
                );

                picked = footageA;
                addFolder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(() => picks == 3);
                Assert.Multiple(() =>
                {
                    Assert.That(
                        configuration.EditorConfig.SharedMediaFolders.Keys,
                        Is.EquivalentTo(new[] { "archive", "footage", "footage 2" })
                    );
                    Assert.That(
                        configuration.EditorConfig.SharedMediaFolders["footage"],
                        Is.EqualTo(Path.TrimEndingDirectorySeparator(footageA))
                    );
                });

                picked = movedArchive;
                OptionsDisplayItem archiveRow = Row(page, "archive");
                archiveRow.BringIntoView();
                HeadlessTestHelpers.Render(3);
                Button more = MoreButton(archiveRow);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem change = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_ChangeLocation);
                change.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    configuration.EditorConfig.SharedMediaFolders.TryGetValue("archive", out string? location)
                    && location == Path.TrimEndingDirectorySeparator(movedArchive)
                );
                menu.Hide();
                HeadlessTestHelpers.Render(3);
                Assert.That(
                    Row(page, "archive").Description,
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(movedArchive))
                );
                Assert.That(viewModel.SharedMediaFolderRows.Single(row => row.Name == "archive").IsMissing, Is.False);

                archiveRow = Row(page, "archive");
                more = MoreButton(archiveRow);
                menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem remove = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Remove);
                remove.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    !configuration.EditorConfig.SharedMediaFolders.ContainsKey("archive")
                );
                menu.Hide();
                HeadlessTestHelpers.Render(3);
                Assert.That(
                    viewModel.SharedMediaFolderRows.Select(row => row.Name),
                    Is.EquivalentTo(new[] { "footage", "footage 2" })
                );

                storage.Verify(
                    provider =>
                        provider.OpenFolderPickerAsync(
                            It.Is<FolderPickerOpenOptions>(options => !options.AllowMultiple)
                        ),
                    Times.Exactly(4)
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
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications: null
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 700,
            };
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
                    Assert.That(
                        page.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Single(text => text.Text == repositoryText)
                            .IsEffectivelyVisible,
                        Is.True
                    );
                });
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
                configuration,
                service,
                api: null,
                requestIdentity: null,
                notifications: null
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);

                Assert.Multiple(() =>
                {
                    Assert.That(
                        viewModel.SharedMediaFolderRows.Single(row => row.Name == "footage").CanPublish,
                        Is.True
                    );
                    Assert.That(
                        viewModel.SharedMediaFolderRows.Single(row => row.Name == "synced").CanPublish,
                        Is.False
                    );
                    Assert.That(
                        viewModel.SharedMediaFolderRows.Single(row => row.Name == "archive").CanPublish,
                        Is.False
                    );
                });
                foreach (
                    (string name, bool expected) in new[] { ("footage", true), ("synced", false), ("archive", false) }
                )
                {
                    OptionsDisplayItem row = Row(page, name);
                    Button more = MoreButton(row);
                    var menu = (FAMenuFlyout)more.Flyout!;
                    menu.ShowAt(more);
                    HeadlessTestHelpers.Render(3);
                    var items = menu.Items.OfType<FAMenuFlyoutItem>().ToArray();
                    FAMenuFlyoutItem changeLocation = items.Single(item =>
                        item.Text == SettingsStrings.SharedMediaFolder_ChangeLocation
                    );
                    FAMenuFlyoutItem publish = items.Single(item =>
                        item.Text == SettingsStrings.SharedMediaFolder_Publish
                    );
                    Assert.Multiple(() =>
                    {
                        Assert.That(publish.IsVisible, Is.EqualTo(expected), name);
                        Assert.That(
                            Array.IndexOf(items, publish),
                            Is.EqualTo(Array.IndexOf(items, changeLocation) + 1),
                            name
                        );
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
            TestFolders.Delete(work);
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
                gitPath,
                Path.Combine(work, "origin.git")
            );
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
            Func<CancellationToken, Task<GitIdentity?>> requestIdentity = _ =>
                Task.FromResult<GitIdentity?>(new GitIdentity("Shared Media Test", "shared-media@example.invalid"));
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity,
                notifications
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 700,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = Row(page, "footage");
                Button more = MoreButton(row);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem publish = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                HeadlessTestHelpers.Render(3);
                await HeadlessTestHelpers.WaitUntilAsync(() => Volatile.Read(ref connectCalls) == 1);
                string publishingText = string.Format(SettingsStrings.SharedMediaFolder_Publishing, "footage");
                Assert.Multiple(() =>
                {
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                    Assert.That(notifications.All.Single().Message, Is.EqualTo(publishingText));
                    Assert.That(notifications.All.Single().Type, Is.EqualTo(NotificationType.Information));
                });

                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                publish = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(Volatile.Read(ref connectCalls), Is.EqualTo(1));
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                });

                gate.SetResult();
                string publishedText = string.Format(SettingsStrings.SharedMediaFolder_Published, "footage", origin);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(item => item.Message == publishedText),
                    timeout: TimeSpan.FromSeconds(30),
                    message: "The published notice was not shown."
                );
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
            TestFolders.Delete(work);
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
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 700,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = Row(page, "footage");
                Button more = MoreButton(row);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem publish = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                string expected = string.Format(SettingsStrings.SharedMediaFolder_PublishSignIn, "footage");
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(item => item.Message == expected),
                    message: "The sign-in notice was not shown."
                );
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
            TestFolders.Delete(work);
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
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 700,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = Row(page, "footage");
                Button more = MoreButton(row);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem publish = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                string expected = string.Format(SettingsStrings.SharedMediaFolder_PublishInsideRepository, "footage");
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(item => item.Message == expected),
                    message: "The inside-repository warning was not shown."
                );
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
            TestFolders.Delete(work);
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
            Func<CancellationToken, Task<GitIdentity?>> requestIdentity = _ =>
                Task.FromResult<GitIdentity?>(new GitIdentity("Shared Media Test", "shared-media@example.invalid"));
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity,
                notifications
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 700,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = Row(page, name);
                Button more = MoreButton(row);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem publish = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                publish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                string expected = string.Format(
                    SettingsStrings.SharedMediaFolder_PublishFailed,
                    name,
                    Strings.HostedGit_InvalidRepositoryName
                );
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(item => item.Message == expected),
                    timeout: TimeSpan.FromSeconds(30),
                    message: "The publish failure notice was not shown."
                );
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
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task Settings_publish_click_shows_the_already_has_a_remote_notice()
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
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications
            );

            await viewModel.PublishSharedMediaFolderAsync(viewModel.SharedMediaFolderRows.Single());

            string publishingText = string.Format(SettingsStrings.SharedMediaFolder_Publishing, "footage");
            string alreadyHasRemoteText = string.Format(
                SettingsStrings.SharedMediaFolder_PublishAlreadyHasRemote,
                "footage",
                remote
            );
            Assert.Multiple(() =>
            {
                Assert.That(notifications.All, Has.Count.EqualTo(2));
                Assert.That(
                    notifications.All.Any(item =>
                        item.Message == publishingText && item.Type == NotificationType.Information
                    ),
                    Is.True
                );
                Notification notice = notifications.All.Single(item => item.Message == alreadyHasRemoteText);
                Assert.That(notice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                Assert.That(notice.Type, Is.EqualTo(NotificationType.Warning));
            });
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task Settings_hosted_folder_without_an_upstream_shows_not_published_and_finishes_publishing()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-finish-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string hostedId = Guid.NewGuid().ToString("D");
            string hostedRemote = $"https://beutl.example/api/v3/git/{hostedId}.git";
            string pushOrigin = await SharedMediaRepositoryServiceTests.CreateBareRepositoryAsync(
                gitPath,
                Path.Combine(work, "push-origin.git")
            );
            string footage = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, footage, hostedRemote);
            await GitTestSupport.RunGitAsync(gitPath, footage, "remote", "set-url", "--push", "origin", pushOrigin);
            string initialHead = await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath,
                footage,
                "clip.png",
                "clip\n",
                "initial"
            );
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(configuration.EditorConfig, CreateLocator(gitPath));
            service.ReconnectHostedRemoteForTesting = (_, _, _, _, _, _) => Task.CompletedTask;
            await service.RefreshRemotesAsync(CancellationToken.None);
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 700,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                SharedMediaFolderRowViewModel row = viewModel.SharedMediaFolderRows.Single();
                OptionsDisplayItem rowView = Row(page, "footage");
                Assert.Multiple(() =>
                {
                    Assert.That(row.Remote, Is.EqualTo(hostedRemote));
                    Assert.That(row.HasRemote, Is.True);
                    Assert.That(row.NeedsPublish, Is.True);
                    Assert.That(row.CanPublish, Is.True);
                    Assert.That(row.CanStartPublish, Is.False);
                    Assert.That(row.CanFinishPublishing, Is.True);
                    Assert.That(row.RepositoryText, Is.EqualTo(SettingsStrings.SharedMediaFolder_NotPublished));
                    Assert.That(
                        rowView
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(text =>
                                text.Text == SettingsStrings.SharedMediaFolder_NotPublished && text.IsEffectivelyVisible
                            ),
                        Is.True
                    );
                });

                Button more = MoreButton(rowView);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem[] items = menu.Items.OfType<FAMenuFlyoutItem>().ToArray();
                FAMenuFlyoutItem publish = items.Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish);
                FAMenuFlyoutItem finish = items.Single(item =>
                    item.Text == SettingsStrings.SharedMediaFolder_FinishPublishing
                );
                Assert.Multiple(() =>
                {
                    Assert.That(publish.IsVisible, Is.False);
                    Assert.That(finish.IsVisible, Is.True);
                });

                finish.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                menu.Hide();
                HeadlessTestHelpers.Render(3);
                string publishedText = string.Format(
                    SettingsStrings.SharedMediaFolder_Published,
                    "footage",
                    hostedRemote
                );
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        notifications.All.Any(item => item.Message == publishedText)
                        && viewModel.SharedMediaFolderRows.SingleOrDefault() is { NeedsPublish: false },
                    timeout: TimeSpan.FromSeconds(30),
                    message: "Finishing the upload did not publish the shared media folder."
                );

                string localHead = (await GitTestSupport.RunGitAsync(gitPath, footage, "rev-parse", "HEAD")).Trim();
                string remoteHead = (await GitTestSupport.RunGitAsync(gitPath, pushOrigin, "rev-parse", "main")).Trim();
                SharedMediaFolderRowViewModel published = viewModel.SharedMediaFolderRows.Single();
                string publishingText = string.Format(SettingsStrings.SharedMediaFolder_Publishing, "footage");
                Assert.Multiple(() =>
                {
                    Assert.That(
                        published.RepositoryText,
                        Is.EqualTo(SettingsStrings.SharedMediaFolder_SyncedWithHostedGit)
                    );
                    Assert.That(published.NeedsPublish, Is.False);
                    Assert.That(published.CanPublish, Is.False);
                    Assert.That(published.CanFinishPublishing, Is.False);
                    Assert.That(service.Current.UnpublishedHostedFolders, Is.Empty);
                    Assert.That(localHead, Is.EqualTo(initialHead));
                    Assert.That(remoteHead, Is.EqualTo(initialHead));
                    Assert.That(
                        notifications.All.Any(item =>
                            item.Message == publishingText && item.Type == NotificationType.Information
                        ),
                        Is.True
                    );
                    Assert.That(
                        notifications.All.Any(item =>
                            item.Message == publishedText && item.Type == NotificationType.Success
                        ),
                        Is.True
                    );
                });

                OptionsDisplayItem publishedRow = Row(page, "footage");
                Button publishedMore = MoreButton(publishedRow);
                var publishedMenu = (FAMenuFlyout)publishedMore.Flyout!;
                publishedMenu.ShowAt(publishedMore);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem[] publishedItems = publishedMenu.Items.OfType<FAMenuFlyoutItem>().ToArray();
                Assert.Multiple(() =>
                {
                    Assert.That(
                        publishedItems.Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish).IsVisible,
                        Is.False
                    );
                    Assert.That(
                        publishedItems
                            .Single(item => item.Text == SettingsStrings.SharedMediaFolder_FinishPublishing)
                            .IsVisible,
                        Is.False
                    );
                });
                publishedMenu.Hide();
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

    [AvaloniaTest]
    public async Task Settings_shows_finish_publishing_when_the_first_publish_push_fails()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-first-failure-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string hostedId = Guid.NewGuid().ToString("D");
            string hostedRemote = $"https://beutl.example/api/v3/git/{hostedId}.git";
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip\n");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(configuration.EditorConfig, CreateLocator(gitPath));
            service.ConnectHostedRemoteForTesting = async (_, _, _, media, ct) =>
            {
                await media.SetRemoteAsync(GitRemoteUrl.Parse(hostedRemote), ct);
                await GitTestSupport.RunGitAsync(
                    gitPath,
                    footage,
                    "remote",
                    "set-url",
                    "--push",
                    "origin",
                    Path.Combine(work, "missing.git")
                );
            };
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: _ =>
                    Task.FromResult<GitIdentity?>(new GitIdentity("Shared Media Test", "shared-media@example.invalid")),
                notifications
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 700,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem rowView = Row(page, "footage");
                Button more = MoreButton(rowView);
                var menu = (FAMenuFlyout)more.Flyout!;
                menu.ShowAt(more);
                HeadlessTestHelpers.Render(3);
                menu.Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish)
                    .RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                menu.Hide();
                HeadlessTestHelpers.Render(3);

                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        notifications.All.Any(item => item.Type == NotificationType.Error)
                        && viewModel.SharedMediaFolderRows.SingleOrDefault() is { NeedsPublish: true },
                    timeout: TimeSpan.FromSeconds(30),
                    message: "A failed first push did not refresh the folder to the unfinished state."
                );

                SharedMediaFolderRowViewModel row = viewModel.SharedMediaFolderRows.Single();
                OptionsDisplayItem refreshedRow = Row(page, "footage");
                Button refreshedMore = MoreButton(refreshedRow);
                var refreshedMenu = (FAMenuFlyout)refreshedMore.Flyout!;
                refreshedMenu.ShowAt(refreshedMore);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem[] items = refreshedMenu.Items.OfType<FAMenuFlyoutItem>().ToArray();
                Assert.Multiple(() =>
                {
                    Assert.That(row.Remote, Is.EqualTo(hostedRemote));
                    Assert.That(row.NeedsPublish, Is.True);
                    Assert.That(row.CanPublish, Is.True);
                    Assert.That(row.CanStartPublish, Is.False);
                    Assert.That(row.CanFinishPublishing, Is.True);
                    Assert.That(row.RepositoryText, Is.EqualTo(SettingsStrings.SharedMediaFolder_NotPublished));
                    Assert.That(service.Current.UnpublishedHostedFolders.Contains("footage"), Is.True);
                    Assert.That(
                        items.Single(item => item.Text == SettingsStrings.SharedMediaFolder_Publish).IsVisible,
                        Is.False
                    );
                    Assert.That(
                        items.Single(item => item.Text == SettingsStrings.SharedMediaFolder_FinishPublishing).IsVisible,
                        Is.True
                    );
                    Assert.That(
                        notifications.All.Any(item =>
                            item.Type == NotificationType.Error && item.Title == Strings.SharedMediaFolder
                        ),
                        Is.True
                    );
                });
                refreshedMenu.Hide();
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
                gitPath,
                gone,
                $"https://beutl.example/api/v3/git/{goneId}.git"
            );
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["clips"] = clips;
            configuration.EditorConfig.SharedMediaFolders["gone"] = gone;
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                CreateLocator(gitPath),
                defaultRoot
            );
            await service.RefreshRemotesAsync(CancellationToken.None);
            // Deleted after its remote was learned: the remote outlives the folder until the next refresh.
            Directory.Delete(gone, recursive: true);
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications: null
            );
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, user) =>
            {
                listCalls++;
                Assert.That(user, Is.SameAs(api.Application.AuthenticatedUser.Value));
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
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
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        listCalls == 1
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Count == 4,
                    message: "The hosted media folders were not listed."
                );
                HeadlessTestHelpers.Render(3);

                SharedMediaFolderRowViewModel goneRow = viewModel.SharedMediaFolderRows.Single(row =>
                    row.Name == "gone"
                );
                Assert.Multiple(() =>
                {
                    Assert.That(service.Current.GetRemote("clips"), Is.EqualTo(linkedRemote));
                    Assert.That(service.Current.GetRemote("gone"), Is.Not.Null);
                    Assert.That(Directory.Exists(service.Current.GetLocation("stock")), Is.True);
                    Assert.That(listCalls, Is.EqualTo(1));
                    Assert.That(goneRow.CanDownload, Is.True);
                    Assert.That(goneRow.Repository!.Id, Is.EqualTo(goneId));
                    Assert.That(
                        viewModel.HostedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "alpha", "empty", "footage", "Zebra" })
                    );
                });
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

    [AvaloniaTest]
    public async Task Load_hosted_media_folders_reports_signed_out_without_listing()
    {
        await using FakeBeutlApi api = FakeBeutlApi.CreateSignedOut();
        var configuration = new GlobalConfiguration();
        using var service = new SharedMediaFolderService(configuration.EditorConfig);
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
            listCalls++;
            return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([]);
        };
        var page = new EditorSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 900,
            Height = 900,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            await Task.Delay(20);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.HostedMediaFolderRows, Is.Empty);
                Assert.That(viewModel.HostedListState.Value, Is.TypeOf<HostedListState.Idle>());
                Assert.That(viewModel.IsHostedListLoadingRowVisible.Value, Is.False);
                Assert.That(viewModel.IsHostedListFailed.Value, Is.False);
                Assert.That(listCalls, Is.Zero);
            });

            HostedMediaFolderListResult result = await viewModel.LoadHostedMediaFoldersAsync(CancellationToken.None);
            using var withoutApi = new EditorSettingsPageViewModel(
                configuration,
                service,
                api: null,
                requestIdentity: null,
                notifications: null
            );
            HostedMediaFolderListResult noApiResult = await withoutApi.LoadHostedMediaFoldersAsync(
                CancellationToken.None
            );
            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<HostedMediaFolderListResult.SignedOut>());
                Assert.That(noApiResult, Is.TypeOf<HostedMediaFolderListResult.SignedOut>());
                Assert.That(listCalls, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Hosted_rows_appear_in_order_between_registered_rows_and_add_folder()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-order-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            string clips = Directory.CreateDirectory(Path.Combine(work, "clips")).FullName;
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["clips"] = clips;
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
                listCalls++;
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
                    Repository(Guid.NewGuid().ToString("D"), "Zebra"),
                    Repository(Guid.NewGuid().ToString("D"), "alpha"),
                    Repository(Guid.NewGuid().ToString("D"), "beta"),
                ]);
            };
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        listCalls == 1
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Count == 3,
                    message: "The hosted media folders were not listed."
                );
                HeadlessTestHelpers.Render(3);

                OptionsDisplayItem[] items = page.GetVisualDescendants().OfType<OptionsDisplayItem>().ToArray();
                OptionsDisplayItem registeredRow = items.Single(row =>
                    row.DataContext is SharedMediaFolderRowViewModel item && item.Name == "clips"
                );
                OptionsDisplayItem[] hostedRows = items
                    .Where(row => row.DataContext is HostedMediaFolderRowViewModel)
                    .ToArray();
                OptionsDisplayItem addRow = items.Single(row => row.Name == "AddSharedMediaFolder");
                int registeredIndex = Array.IndexOf(items, registeredRow);
                int addIndex = Array.IndexOf(items, addRow);
                int[] hostedIndices = hostedRows.Select(row => Array.IndexOf(items, row)).ToArray();
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.SharedMediaFolderRows.Select(row => row.Name), Is.EqualTo(new[] { "clips" }));
                    Assert.That(
                        viewModel.HostedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "alpha", "beta", "Zebra" })
                    );
                    Assert.That(hostedIndices.Min(), Is.GreaterThan(registeredIndex));
                    Assert.That(hostedIndices.Max(), Is.LessThan(addIndex));
                    Assert.That(
                        hostedRows.Select(row => ((HostedMediaFolderRowViewModel)row.DataContext!).Name),
                        Is.EqualTo(new[] { "alpha", "beta", "Zebra" })
                    );
                });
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

    [AvaloniaTest]
    public async Task Signed_out_shows_no_hosted_rows_and_signing_in_and_out_follows_the_account()
    {
        await using FakeBeutlApi api = FakeBeutlApi.CreateSignedOut();
        string defaultRoot = Path.Combine(
            Path.GetTempPath(),
            "beutl-shared-settings-signin-" + Guid.NewGuid().ToString("N")
        );
        var configuration = new GlobalConfiguration();
        using var service = new SharedMediaFolderService(configuration.EditorConfig, installation: null, defaultRoot);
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
            listCalls++;
            return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
                Repository(Guid.NewGuid().ToString("D"), "footage"),
            ]);
        };
        var page = new EditorSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 900,
            Height = 900,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            await Task.Delay(20);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(listCalls, Is.Zero);
                Assert.That(viewModel.HostedMediaFolderRows, Is.Empty);
                Assert.That(viewModel.HostedListState.Value, Is.TypeOf<HostedListState.Idle>());
            });

            AccountTestSupport.SetAuthenticatedUser(api.Application, "owner");
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                    listCalls == 1
                    && viewModel.HostedMediaFolderRows.Count == 1
                    && viewModel.HostedListState.Value is HostedListState.Idle,
                message: "The hosted rows did not appear after signing in."
            );
            Assert.That(viewModel.HostedMediaFolderRows.Select(row => row.Name), Is.EqualTo(new[] { "footage" }));

            AccountTestSupport.SetAuthenticatedUser(api.Application, null);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => viewModel.HostedMediaFolderRows.Count == 0,
                message: "The hosted rows did not clear after signing out."
            );
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.HostedMediaFolderRows, Is.Empty);
                Assert.That(listCalls, Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Registered_names_hide_hosted_rows_and_a_missing_folder_downloads_itself()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-missing-download-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            Directory.CreateDirectory(defaultRoot);
            string missingFootage = Path.Combine(work, "missing", "footage");
            string archive = Directory.CreateDirectory(Path.Combine(work, "archive")).FullName;
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = missingFootage;
            configuration.EditorConfig.SharedMediaFolders["archive"] = archive;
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
            GitRepositorySummary footageRepository = Repository(Guid.NewGuid().ToString("D"), "footage");
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                listCalls++;
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
                    Repository(Guid.NewGuid().ToString("D"), "other"),
                    footageRepository,
                    Repository(Guid.NewGuid().ToString("D"), "archive"),
                ]);
            };
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        listCalls == 1
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Count == 1,
                    message: "The hosted media folders were not listed."
                );
                HeadlessTestHelpers.Render(3);

                SharedMediaFolderRowViewModel footage = viewModel.SharedMediaFolderRows.Single(row =>
                    row.Name == "footage"
                );
                SharedMediaFolderRowViewModel archiveRow = viewModel.SharedMediaFolderRows.Single(row =>
                    row.Name == "archive"
                );
                OptionsDisplayItem footageRow = Row(page, "footage");
                TextBlock stateLabel = footageRow
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(text => text.Text == SettingsStrings.SharedMediaFolder_NotOnThisComputer);
                DropDownButton downloadButton = DownloadButton(footageRow);
                FAMenuFlyout menu = OpenDownloadMenu(page, footageRow);
                string firstDestination = FirstDownloadDestination(viewModel, footage);
                FAMenuFlyoutItem firstDestinationItem = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => Equals(item.Tag, firstDestination));
                Assert.Multiple(() =>
                {
                    Assert.That(footage.IsMissing, Is.True);
                    Assert.That(footage.CanDownload, Is.True);
                    Assert.That(footage.Repository, Is.SameAs(footageRepository));
                    Assert.That(footage.ShowStateLabel, Is.False);
                    Assert.That(archiveRow.CanDownload, Is.False);
                    Assert.That(viewModel.HostedMediaFolderRows.Select(row => row.Name), Is.EqualTo(new[] { "other" }));
                    Assert.That(
                        footageRow
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(text =>
                                text.Text == SettingsStrings.SharedMediaFolder_MissingCanDownload
                                && text.IsEffectivelyVisible
                            ),
                        Is.True
                    );
                    Assert.That(stateLabel.IsEffectivelyVisible, Is.False);
                    Assert.That(downloadButton.IsEffectivelyVisible, Is.True);
                    Assert.That(Equals(downloadButton.Content, SettingsStrings.SharedMediaFolder_Download), Is.True);
                    Assert.That(
                        AutomationProperties.GetName(downloadButton),
                        Is.EqualTo(string.Format(SettingsStrings.SharedMediaFolder_DownloadNamed, "footage"))
                    );
                    Assert.That(
                        menu.Items.OfType<FAMenuFlyoutItem>().First().Text,
                        Is.EqualTo(Strings.SharedMediaFolder_DownloadTo)
                    );
                    Assert.That(firstDestination, Is.EqualTo(Path.TrimEndingDirectorySeparator(missingFootage)));
                    Assert.That(firstDestinationItem, Is.Not.Null);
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
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task Download_menu_lists_the_header_destinations_separator_and_choose_another_location()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-download-menu-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            Directory.CreateDirectory(defaultRoot);
            string clips = Directory.CreateDirectory(Path.Combine(work, "a", "clips")).FullName;
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["clips"] = clips;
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
                listCalls++;
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
                    Repository(Guid.NewGuid().ToString("D"), "footage"),
                ]);
            };
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        listCalls == 1
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Count == 1,
                    message: "The hosted media folders were not listed."
                );
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = HostedRow(page, "footage");
                FAMenuFlyout menu = OpenDownloadMenu(page, row);
                IReadOnlyList<string> destinations = viewModel.GetDownloadDestinations(
                    viewModel.HostedMediaFolderRows.Single()
                );
                object[] items = menu.Items.Cast<object>().ToArray();
                Assert.Multiple(() =>
                {
                    Assert.That(
                        destinations,
                        Is.EqualTo(new[] { Path.Combine(defaultRoot, "footage"), Path.Combine(work, "a", "footage") })
                    );
                    Assert.That(items, Has.Length.EqualTo(destinations.Count + 3));
                    Assert.That(items[0], Is.TypeOf<FAMenuFlyoutItem>());
                    var header = (FAMenuFlyoutItem)items[0];
                    Assert.That(header.Text, Is.EqualTo(Strings.SharedMediaFolder_DownloadTo));
                    Assert.That(header.IsEnabled, Is.False);
                    IReadOnlyList<string> labels = SharedMediaDownloadMenu.FormatDestinations(destinations);
                    for (int i = 0; i < destinations.Count; i++)
                    {
                        var destinationItem = (FAMenuFlyoutItem)items[i + 1];
                        Assert.That(destinationItem.Text, Is.EqualTo(labels[i]));
                        Assert.That(destinationItem.Tag, Is.EqualTo(destinations[i]));
                        Assert.That(ToolTip.GetTip(destinationItem), Is.EqualTo(destinations[i]));
                        Assert.That(destinationItem.IconSource, Is.InstanceOf<FluentIconSource>());
                        Assert.That(
                            ((FluentIconSource)destinationItem.IconSource!).Icon,
                            Is.EqualTo(FluentIcon.Folder)
                        );
                    }

                    Assert.That(items[destinations.Count + 1], Is.TypeOf<FAMenuFlyoutSeparator>());
                    var elsewhere = (FAMenuFlyoutItem)items[^1];
                    Assert.That(elsewhere.Text, Is.EqualTo(Strings.SharedMediaFolder_DownloadElsewhere));
                    Assert.That(((FluentIconSource)elsewhere.IconSource!).Icon, Is.EqualTo(FluentIcon.FolderOpen));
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
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task Choosing_a_destination_downloads_it_shows_progress_and_registers_the_row()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-download-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            var configuration = new GlobalConfiguration();
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                installation: null,
                defaultRoot
            );
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications
            );
            GitRepositorySummary footage = Repository(Guid.NewGuid().ToString("D"), "footage");
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                listCalls++;
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([footage]);
            };
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int cloneCalls = 0;
            string? clonedName = null;
            string? clonedUrl = null;
            string? clonedDestination = null;
            viewModel.CloneHostedMediaFolderForTesting = async (name, url, destination, _, cancellationToken) =>
            {
                Interlocked.Increment(ref cloneCalls);
                clonedName = name;
                clonedUrl = url;
                clonedDestination = destination;
                Directory.CreateDirectory(destination);
                started.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
                return new SharedMediaCloneResult.Cloned(destination);
            };
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        listCalls == 1
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Count == 1,
                    message: "The hosted media folders were not listed."
                );
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = HostedRow(page, "footage");
                FAMenuFlyout menu = OpenDownloadMenu(page, row);
                string destination = Path.Combine(defaultRoot, "footage");
                FAMenuFlyoutItem destinationItem = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => Equals(item.Tag, destination));
                destinationItem.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.HostedMediaFolderRows.SingleOrDefault()?.IsDownloading == true,
                    message: "The hosted row did not show the download."
                );
                HeadlessTestHelpers.Render(3);
                HostedMediaFolderRowViewModel downloading = viewModel.HostedMediaFolderRows.Single();
                Assert.Multiple(() =>
                {
                    Assert.That(cloneCalls, Is.EqualTo(1));
                    Assert.That(clonedName, Is.EqualTo("footage"));
                    Assert.That(clonedUrl, Is.EqualTo(footage.Url));
                    Assert.That(clonedDestination, Is.EqualTo(destination));
                    Assert.That(downloading.IsDownloading, Is.True);
                    Assert.That(downloading.DownloadDestination, Is.EqualTo(destination));
                    Assert.That(
                        downloading.ProgressText,
                        Is.EqualTo(SettingsStrings.SharedMediaFolder_DownloadPreparing)
                    );
                    Assert.That(downloading.Percentage, Is.Null);
                    Assert.That(notifications.All, Is.Empty);
                });

                gate.SetResult();
                string clonedText = string.Format(SettingsStrings.SharedMediaFolder_Cloned, "footage", destination);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => notifications.All.Any(notification => notification.Message == clonedText),
                    message: "The cloned notice was not shown."
                );
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        viewModel.SharedMediaFolderRows.Any(item =>
                            item.Name == "footage" && item.Location == destination
                        )
                        && viewModel.HostedMediaFolderRows.Count == 0
                        && service.FindDownload("footage") is null,
                    message: "The downloaded folder did not become a registered row."
                );
                HeadlessTestHelpers.Render(3);
                Notification notice = notifications.All.Single(notification => notification.Message == clonedText);
                Assert.Multiple(() =>
                {
                    Assert.That(notice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                    Assert.That(notice.Type, Is.EqualTo(NotificationType.Success));
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                    Assert.That(notifications.All.Any(item => item.Type == NotificationType.Information), Is.False);
                    Assert.That(configuration.EditorConfig.SharedMediaFolders["footage"], Is.EqualTo(destination));
                    Assert.That(viewModel.SharedMediaFolderRows.Single().Location, Is.EqualTo(destination));
                    Assert.That(service.GetLastDownloadFailure("footage"), Is.Null);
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
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task A_failed_download_shows_its_reason_on_the_row_and_the_failure_notice()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-download-failed-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            var configuration = new GlobalConfiguration();
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                installation: null,
                defaultRoot
            );
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications
            );
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                listCalls++;
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
                    Repository(Guid.NewGuid().ToString("D"), "footage"),
                ]);
            };
            const string reason = "offline";
            int cloneCalls = 0;
            viewModel.CloneHostedMediaFolderForTesting = (_, _, _, _, _) =>
            {
                if (Interlocked.Increment(ref cloneCalls) == 1)
                    return Task.FromResult<SharedMediaCloneResult>(new SharedMediaCloneResult.Failed(reason));
                return Task.FromException<SharedMediaCloneResult>(new InvalidOperationException("disk full"));
            };
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        listCalls == 1
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Count == 1,
                    message: "The hosted media folders were not listed."
                );
                string destination = Path.Combine(defaultRoot, "footage");

                await viewModel.DownloadAsync(viewModel.HostedMediaFolderRows.Single(), destination);

                string rowFailure = string.Format(SettingsStrings.SharedMediaFolder_DownloadFailedOnRow, reason);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.HostedMediaFolderRows.SingleOrDefault()?.FailureText == rowFailure,
                    message: "The failure did not show on the hosted row."
                );
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem rowView = HostedRow(page, "footage");
                HostedMediaFolderRowViewModel row = viewModel.HostedMediaFolderRows.Single();
                TextBlock failureLine = rowView
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(text => text.Text == rowFailure);
                string failedText = string.Format(SettingsStrings.SharedMediaFolder_CloneFailed, "footage", reason);
                Notification failureNotice = notifications.All.Single(notification =>
                    notification.Message == failedText
                );
                Assert.Multiple(() =>
                {
                    Assert.That(row.FailureText, Is.EqualTo(rowFailure));
                    Assert.That(row.DescriptionLine, Is.TypeOf<TextBlock>());
                    Assert.That(failureLine.IsEffectivelyVisible, Is.True);
                    Assert.That(row.Icon.ToString(), Is.EqualTo("CloudError"));
                    Assert.That(failureNotice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                    Assert.That(failureNotice.Type, Is.EqualTo(NotificationType.Error));
                    Assert.That(notifications.All, Has.Count.EqualTo(1));
                    Assert.That(configuration.EditorConfig.SharedMediaFolders.ContainsKey("footage"), Is.False);
                    Assert.That(viewModel.SharedMediaFolderRows, Is.Empty);
                });

                await viewModel.DownloadAsync(viewModel.HostedMediaFolderRows.Single(), destination);
                string exceptionRowFailure = string.Format(
                    SettingsStrings.SharedMediaFolder_DownloadFailedOnRow,
                    "disk full"
                );
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.HostedMediaFolderRows.SingleOrDefault()?.FailureText == exceptionRowFailure,
                    message: "The exception failure did not show on the hosted row."
                );
                string exceptionText = string.Format(
                    SettingsStrings.SharedMediaFolder_CloneFailed,
                    "footage",
                    "disk full"
                );
                Notification exceptionNotice = notifications.All.Single(notification =>
                    notification.Message == exceptionText
                );
                Assert.Multiple(() =>
                {
                    Assert.That(exceptionNotice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                    Assert.That(exceptionNotice.Type, Is.EqualTo(NotificationType.Error));
                    Assert.That(notifications.All, Has.Count.EqualTo(2));
                    Assert.That(configuration.EditorConfig.SharedMediaFolders.ContainsKey("footage"), Is.False);
                    Assert.That(
                        viewModel.HostedMediaFolderRows.Select(item => item.Name),
                        Is.EqualTo(new[] { "footage" })
                    );
                });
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

    [AvaloniaTest]
    public async Task Cancel_cancels_the_download_and_shows_canceling()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-download-cancel-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            var configuration = new GlobalConfiguration();
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                installation: null,
                defaultRoot
            );
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications
            );
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                listCalls++;
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
                    Repository(Guid.NewGuid().ToString("D"), "footage"),
                ]);
            };
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAfterCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.CloneHostedMediaFolderForTesting = async (_, _, _, _, cancellationToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    canceled.TrySetResult();
                    await releaseAfterCancel.Task;
                    throw;
                }

                return new SharedMediaCloneResult.Cloned(defaultRoot);
            };
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        listCalls == 1
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Count == 1,
                    message: "The hosted media folders were not listed."
                );
                HeadlessTestHelpers.Render(3);
                string destination = Path.Combine(defaultRoot, "footage");
                Task download = viewModel.DownloadAsync(viewModel.HostedMediaFolderRows.Single(), destination);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.HostedMediaFolderRows.SingleOrDefault()?.IsDownloading == true,
                    message: "The hosted row did not show the download."
                );
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem rowView = HostedRow(page, "footage");
                Button cancelButton = rowView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => Equals(button.Content, Strings.Cancel));
                Assert.That(cancelButton.IsEffectivelyVisible, Is.True);
                cancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await canceled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.HostedMediaFolderRows.SingleOrDefault()?.IsCanceling == true,
                    message: "The hosted row did not show that the download is canceling."
                );
                HeadlessTestHelpers.Render(2);
                HostedMediaFolderRowViewModel canceling = viewModel.HostedMediaFolderRows.Single();
                Assert.Multiple(() =>
                {
                    Assert.That(canceling.IsDownloading, Is.True);
                    Assert.That(canceling.IsCanceling, Is.True);
                    Assert.That(
                        canceling.ProgressText,
                        Is.EqualTo(SettingsStrings.SharedMediaFolder_DownloadCanceling)
                    );
                    Assert.That(canceling.CanCancel, Is.False);
                    Assert.That(cancelButton.IsEnabled, Is.False);
                    Assert.That(service.FindDownload("footage"), Is.Not.Null);
                });

                releaseAfterCancel.SetResult();
                await download.WaitAsync(TimeSpan.FromSeconds(10));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        viewModel.HostedMediaFolderRows.SingleOrDefault()?.IsDownloading == false
                        && service.FindDownload("footage") is null,
                    message: "The canceled download did not finish."
                );
                Assert.Multiple(() =>
                {
                    Assert.That(notifications.All, Is.Empty);
                    Assert.That(configuration.EditorConfig.SharedMediaFolders.ContainsKey("footage"), Is.False);
                    Assert.That(service.GetLastDownloadFailure("footage"), Is.Null);
                });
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

    [AvaloniaTest]
    public async Task Quick_hosted_list_does_not_show_the_loading_row()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-quick-load-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            var configuration = new GlobalConfiguration();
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
            // Takes some time, but well under the 0.5 s after which the loading row may show.
            viewModel.ListHostedMediaFoldersForTesting = async (cancellationToken, _) =>
            {
                listCalls++;
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                return [Repository(Guid.NewGuid().ToString("D"), "footage")];
            };
            bool loadingRowShown = false;
            using IDisposable watch = viewModel.IsHostedListLoadingRowVisible.Subscribe(visible =>
                loadingRowShown |= visible
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    listCalls == 1 && viewModel.HostedMediaFolderRows.Count == 1
                );
                // Past the moment a delayed loading row would have shown.
                await Task.Delay(TimeSpan.FromMilliseconds(600));
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem loadingRow = page.GetVisualDescendants()
                    .OfType<OptionsDisplayItem>()
                    .Single(row => row.Name == "HostedListLoadingRow");
                Assert.Multiple(() =>
                {
                    Assert.That(loadingRowShown, Is.False, "The loading row showed for a list that took 0.1 s.");
                    Assert.That(viewModel.HostedListState.Value, Is.TypeOf<HostedListState.Idle>());
                    Assert.That(viewModel.IsHostedListLoadingRowVisible.Value, Is.False);
                    Assert.That(loadingRow.IsEffectivelyVisible, Is.False);
                });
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

    [AvaloniaTest]
    public async Task A_slow_hosted_list_shows_the_loading_row_after_half_a_second()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-slow-load-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            var configuration = new GlobalConfiguration();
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
            // The list stays on its way until the loading row has been checked, however slowly the test runs.
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.ListHostedMediaFoldersForTesting = async (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                await answer.Task;
                return new GitRepositorySummary[] { Repository(Guid.NewGuid().ToString("D"), "footage") };
            };
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(1);
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.HostedListState.Value, Is.TypeOf<HostedListState.Loading>());
                    Assert.That(viewModel.IsHostedListLoadingRowVisible.Value, Is.False);
                });

                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.IsHostedListLoadingRowVisible.Value,
                    TimeSpan.FromSeconds(3),
                    "The loading row did not appear after 500 ms."
                );
                HeadlessTestHelpers.Render(2);
                OptionsDisplayItem loadingRow = page.GetVisualDescendants()
                    .OfType<OptionsDisplayItem>()
                    .Single(row => row.Name == "HostedListLoadingRow");
                Assert.Multiple(() =>
                {
                    Assert.That(loadingRow.IsEffectivelyVisible, Is.True);
                    Assert.That(
                        loadingRow
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(text =>
                                text.Text == SettingsStrings.SharedMediaFolder_CheckingHostedGit
                                && text.IsEffectivelyVisible
                            ),
                        Is.True
                    );
                    ProgressRing? ring = loadingRow.GetVisualDescendants().OfType<ProgressRing>().SingleOrDefault();
                    Assert.That(ring, Is.Not.Null);
                    Assert.That(ring!.Width, Is.EqualTo(20));
                    Assert.That(ring.Height, Is.EqualTo(20));
                });

                answer.SetResult();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        Volatile.Read(ref listCalls) == 1
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Any(row => row.Name == "footage"),
                    TimeSpan.FromSeconds(5),
                    "The hosted rows did not appear after the slow load."
                );
                HeadlessTestHelpers.Render(2);
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.IsHostedListLoadingRowVisible.Value, Is.False);
                    Assert.That(loadingRow.IsEffectivelyVisible, Is.False);
                });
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

    [AvaloniaTest]
    public async Task Hosted_list_failure_shows_the_failed_row_and_retry_lists_again()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-list-failed-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            var configuration = new GlobalConfiguration();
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
                if (Interlocked.Increment(ref listCalls) == 1)
                    throw new InvalidOperationException("boom");
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
                    Repository(Guid.NewGuid().ToString("D"), "footage"),
                ]);
            };
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => Volatile.Read(ref listCalls) == 1 && viewModel.IsHostedListFailed.Value,
                    message: "The listing failure did not show."
                );
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem failedRow = page.GetVisualDescendants()
                    .OfType<OptionsDisplayItem>()
                    .Single(row => row.Name == "HostedListFailedRow");
                Assert.Multiple(() =>
                {
                    Assert.That(failedRow.IsEffectivelyVisible, Is.True);
                    Assert.That(failedRow.Header, Is.EqualTo(SettingsStrings.SharedMediaFolder_HostedListFailed));
                    Assert.That(failedRow.Description, Is.EqualTo(Strings.HostedGit_RequestFailed));
                    Assert.That(viewModel.HostedListFailureMessage.Value, Is.EqualTo(Strings.HostedGit_RequestFailed));
                    Assert.That(viewModel.HostedMediaFolderRows, Is.Empty);
                });
                Button retry = failedRow
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => button.Name == "RetryHostedMediaFoldersButton");
                retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        Volatile.Read(ref listCalls) == 2
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Any(row => row.Name == "footage"),
                    message: "Retry did not list the hosted folders again."
                );
                HeadlessTestHelpers.Render(3);
                Assert.Multiple(() =>
                {
                    Assert.That(failedRow.IsEffectivelyVisible, Is.False);
                    Assert.That(viewModel.IsHostedListFailed.Value, Is.False);
                    Assert.That(HostedRow(page, "footage").IsEffectivelyVisible, Is.True);
                });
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

    [AvaloniaTest]
    public async Task Choosing_another_location_picks_a_parent_and_downloads_inside_it()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-download-elsewhere-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Directory.CreateDirectory(Path.Combine(work, "media")).FullName;
            var configuration = new GlobalConfiguration();
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                installation: null,
                defaultRoot
            );
            using var notifications = new NotificationCapture();
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api.Application,
                requestIdentity: null,
                notifications
            );
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                listCalls++;
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
                    Repository(Guid.NewGuid().ToString("D"), "footage"),
                ]);
            };
            var cloned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.CloneHostedMediaFolderForTesting = (_, _, destination, _, _) =>
            {
                Directory.CreateDirectory(destination);
                cloned.TrySetResult(destination);
                return Task.FromResult<SharedMediaCloneResult>(new SharedMediaCloneResult.Cloned(destination));
            };
            string chosen = Directory.CreateDirectory(Path.Combine(work, "chosen")).FullName;
            var startFolder = new Mock<IStorageFolder>();
            var pickedFolder = new Mock<IStorageFolder>();
            pickedFolder.Setup(item => item.Path).Returns(new Uri(chosen));
            var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
            storage
                .Setup(provider => provider.TryGetFolderFromPathAsync(It.IsAny<Uri>()))
                .ReturnsAsync(startFolder.Object);
            storage
                .Setup(provider => provider.OpenFolderPickerAsync(It.IsAny<FolderPickerOpenOptions>()))
                .ReturnsAsync(() => new[] { pickedFolder.Object });
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            TestStorageProviderFactory.SetProvider(window, storage.Object);
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        listCalls == 1
                        && viewModel.HostedListState.Value is HostedListState.Idle
                        && viewModel.HostedMediaFolderRows.Count == 1,
                    message: "The hosted media folders were not listed."
                );
                HeadlessTestHelpers.Render(3);
                OptionsDisplayItem row = HostedRow(page, "footage");
                FAMenuFlyout menu = OpenDownloadMenu(page, row);
                FAMenuFlyoutItem elsewhere = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Single(item => item.Text == Strings.SharedMediaFolder_DownloadElsewhere);
                elsewhere.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                string destination = await cloned.Task.WaitAsync(TimeSpan.FromSeconds(10));
                string expectedDestination = Path.Combine(Path.TrimEndingDirectorySeparator(chosen), "footage");
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        configuration.EditorConfig.SharedMediaFolders.TryGetValue("footage", out string? location)
                        && location == expectedDestination,
                    message: "The folder chosen elsewhere was not downloaded."
                );
                string pickerTitle = string.Format(Strings.SharedMediaFolder_ChooseDownloadParent, "footage");
                Assert.Multiple(() =>
                {
                    Assert.That(destination, Is.EqualTo(expectedDestination));
                    Assert.That(
                        notifications.All.Any(item =>
                            item.Message
                            == string.Format(SettingsStrings.SharedMediaFolder_Cloned, "footage", expectedDestination)
                        ),
                        Is.True
                    );
                });
                storage.Verify(provider => provider.TryGetFolderFromPathAsync(It.IsAny<Uri>()), Times.Once);
                storage.Verify(
                    provider =>
                        provider.OpenFolderPickerAsync(
                            It.Is<FolderPickerOpenOptions>(options =>
                                options.Title == pickerTitle
                                && ReferenceEquals(options.SuggestedStartLocation, startFolder.Object)
                                && !options.AllowMultiple
                            )
                        ),
                    Times.Once
                );
                menu.Hide();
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

    [AvaloniaTest]
    public async Task Settings_row_shows_synced_for_hosted_git_and_the_url_for_another_remote()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-synced-").FullName;
        try
        {
            string hostedId = Guid.NewGuid().ToString("D");
            string hostedRemote = $"https://beutl.example/api/v3/git/{hostedId}.git";
            const string githubRemote = "https://github.com/example-studio/footage.git";
            string hostedFolder = Path.Combine(work, "clips");
            string githubFolder = Path.Combine(work, "footage");
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, hostedFolder, hostedRemote);
            await SharedMediaRepositoryServiceTests.CommitAsync(gitPath, hostedFolder, "clip.png", "clip\n", "initial");
            await SharedMediaRepositoryServiceTests.SetUpstreamAsync(gitPath, hostedFolder);
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(gitPath, githubFolder, githubRemote);
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["clips"] = hostedFolder;
            configuration.EditorConfig.SharedMediaFolders["footage"] = githubFolder;
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig,
                CreateLocator(gitPath),
                Path.Combine(work, "media")
            );
            await service.RefreshRemotesAsync(CancellationToken.None);
            using var viewModel = new EditorSettingsPageViewModel(
                configuration,
                service,
                api: null,
                requestIdentity: null,
                notifications: null
            );
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                SharedMediaFolderRowViewModel clips = viewModel.SharedMediaFolderRows.Single(row =>
                    row.Name == "clips"
                );
                SharedMediaFolderRowViewModel footage = viewModel.SharedMediaFolderRows.Single(row =>
                    row.Name == "footage"
                );
                string repositoryText = string.Format(SettingsStrings.SharedMediaFolder_Repository, githubRemote);
                Assert.Multiple(() =>
                {
                    Assert.That(
                        clips.RepositoryText,
                        Is.EqualTo(SettingsStrings.SharedMediaFolder_SyncedWithHostedGit)
                    );
                    Assert.That(footage.RepositoryText, Is.EqualTo(repositoryText));
                    Assert.That(
                        page.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(text =>
                                text.Text == SettingsStrings.SharedMediaFolder_SyncedWithHostedGit
                                && text.IsEffectivelyVisible
                            ),
                        Is.True
                    );
                    Assert.That(
                        page.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(text => text.Text == repositoryText && text.IsEffectivelyVisible),
                        Is.True
                    );
                });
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

    [AvaloniaTest]
    public async Task A_running_download_of_an_unlisted_folder_keeps_a_row_with_cancel()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-unlisted-download-").FullName;
        try
        {
            await using FakeBeutlApi api = FakeBeutlApi.CreateSignedOut();
            string defaultRoot = Path.Combine(work, "media");
            var configuration = new GlobalConfiguration();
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
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            // Started elsewhere for a folder Settings does not list, as Missing Media does for another remote.
            string destination = Path.Combine(work, "elsewhere", "clips");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<SharedMediaCloneResult> download = service.CloneWithOverrideAsync(
                "clips",
                "https://example.com/studio/clips.git",
                destination,
                api.Application,
                async (_, _, _, progress, _, cancellationToken) =>
                {
                    progress.Report("Receiving objects:  10% (1/10)");
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return new SharedMediaCloneResult.Cloned(destination);
                },
                CancellationToken.None
            );
            try
            {
                window.Show();
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.HostedMediaFolderRows.SingleOrDefault() is { Name: "clips", IsDownloading: true },
                    message: "The running download got no row."
                );
                HostedMediaFolderRowViewModel row = viewModel.HostedMediaFolderRows.Single();
                OptionsDisplayItem rowView = HostedRow(page, "clips");
                Button cancelButton = rowView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => Equals(button.Content, Strings.Cancel));
                Assert.Multiple(() =>
                {
                    Assert.That(row.CanDownload, Is.False);
                    Assert.That(row.CanStartDownload, Is.False);
                    Assert.That(
                        row.Description,
                        Is.EqualTo(string.Format(SettingsStrings.SharedMediaFolder_DownloadingTo, destination))
                    );
                    Assert.That(cancelButton.IsEffectivelyVisible, Is.True);
                    Assert.That(
                        rowView
                            .GetVisualDescendants()
                            .OfType<DropDownButton>()
                            .Any(button => button.IsEffectivelyVisible),
                        Is.False
                    );
                });

                cancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.That(
                    await download.WaitAsync(TimeSpan.FromSeconds(10)),
                    Is.TypeOf<SharedMediaCloneResult.Canceled>()
                );
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.HostedMediaFolderRows.Count == 0,
                    message: "The row of the canceled download stayed."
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

    [AvaloniaTest]
    public async Task A_missing_registered_folder_shows_its_download_and_its_failure_on_its_row()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-settings-missing-download-").FullName;
        try
        {
            await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
            string defaultRoot = Path.Combine(work, "media");
            string missing = Path.Combine(work, "missing", "footage");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = missing;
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
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
                Task.FromResult<IReadOnlyList<GitRepositorySummary>>([
                    Repository(Guid.NewGuid().ToString("D"), "footage"),
                ]);
            var page = new EditorSettingsPage { DataContext = viewModel };
            var window = new Window
            {
                Content = page,
                Width = 900,
                Height = 900,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.SharedMediaFolderRows.SingleOrDefault()?.CanDownload == true,
                    message: "The missing folder did not offer the download."
                );
                string remote = viewModel.SharedMediaFolderRows.Single().Repository!.Url;
                string destination = Path.Combine(work, "elsewhere", "footage");
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Task<SharedMediaCloneResult> download = service.CloneWithOverrideAsync(
                    "footage",
                    remote,
                    destination,
                    api.Application,
                    async (_, _, _, progress, _, cancellationToken) =>
                    {
                        progress.Report("Receiving objects:  30% (3/10)");
                        await release.Task.WaitAsync(cancellationToken);
                        return new SharedMediaCloneResult.Failed("The server went away.");
                    },
                    CancellationToken.None
                );
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.SharedMediaFolderRows.SingleOrDefault() is { IsDownloading: true, Percentage: 30 },
                    message: "The missing folder's row did not show the download."
                );
                SharedMediaFolderRowViewModel downloading = viewModel.SharedMediaFolderRows.Single();
                Assert.Multiple(() =>
                {
                    Assert.That(
                        downloading.Description,
                        Is.EqualTo(string.Format(SettingsStrings.SharedMediaFolder_DownloadingTo, destination))
                    );
                    Assert.That(downloading.DescriptionLine, Is.EqualTo("Receiving objects"));
                    Assert.That(downloading.ShowStateLabel, Is.False);
                    Assert.That(downloading.CanStartDownload, Is.False);
                    Assert.That(downloading.ShowsDownloadArea, Is.True);
                });

                release.SetResult();
                Assert.That(
                    await download.WaitAsync(TimeSpan.FromSeconds(10)),
                    Is.TypeOf<SharedMediaCloneResult.Failed>()
                );
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        viewModel.SharedMediaFolderRows.SingleOrDefault() is { IsDownloading: false, HasFailure: true },
                    message: "The failure did not reach the missing folder's row."
                );
                SharedMediaFolderRowViewModel failed = viewModel.SharedMediaFolderRows.Single();
                Assert.Multiple(() =>
                {
                    Assert.That(failed.Description, Is.EqualTo(missing));
                    Assert.That(failed.DescriptionLine, Is.InstanceOf<TextBlock>());
                    Assert.That(
                        ((TextBlock)failed.DescriptionLine!).Text,
                        Is.EqualTo(
                            string.Format(
                                SettingsStrings.SharedMediaFolder_DownloadFailedOnRow,
                                "The server went away."
                            )
                        )
                    );
                    Assert.That(failed.CanStartDownload, Is.True);
                });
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

    [AvaloniaTest]
    public async Task Signing_out_while_the_list_is_on_its_way_keeps_its_folders_away()
    {
        await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
        string defaultRoot = Path.Combine(
            Path.GetTempPath(),
            "beutl-shared-settings-signout-" + Guid.NewGuid().ToString("N")
        );
        var configuration = new GlobalConfiguration();
        using var service = new SharedMediaFolderService(configuration.EditorConfig, installation: null, defaultRoot);
        using var viewModel = new EditorSettingsPageViewModel(
            configuration,
            service,
            api.Application,
            requestIdentity: null,
            notifications: null
        );
        // A server answer already on its way does not stop when the request is canceled.
        var answer = new TaskCompletionSource<IReadOnlyList<GitRepositorySummary>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int listCalls = 0;
        viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
        {
            listCalls++;
            return answer.Task;
        };
        var page = new EditorSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 900,
            Height = 900,
        };
        try
        {
            window.Show();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => listCalls == 1 && viewModel.HostedListState.Value is HostedListState.Loading,
                message: "The hosted list was not requested."
            );

            AccountTestSupport.SetAuthenticatedUser(api.Application, null);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => viewModel.HostedListState.Value is HostedListState.Idle,
                message: "Signing out did not end the loading state."
            );
            answer.SetResult([Repository(Guid.NewGuid().ToString("D"), "footage")]);
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render(2);

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.HostedMediaFolderRows, Is.Empty);
                Assert.That(viewModel.HostedListState.Value, Is.TypeOf<HostedListState.Idle>());
                Assert.That(listCalls, Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static GitRepositorySummary Repository(string id, string name, string kind = GitRepositoryKinds.Media)
    {
        var timestamp = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        return new GitRepositorySummary(id, name, $"https://beutl.example/api/v3/git/{id}.git", timestamp, timestamp)
        {
            Kind = kind,
        };
    }

    private static OptionsDisplayItem HostedRow(EditorSettingsPage page, string name)
    {
        HeadlessTestHelpers.Render(3);
        return page.GetVisualDescendants()
            .OfType<OptionsDisplayItem>()
            .Single(row => row.DataContext is HostedMediaFolderRowViewModel item && item.Name == name);
    }

    private static DropDownButton DownloadButton(OptionsDisplayItem row)
    {
        row.BringIntoView();
        HeadlessTestHelpers.Render();
        return row.ActionButton!.GetVisualDescendants()
            .OfType<DropDownButton>()
            .Single(button => button.Flyout is FAMenuFlyout);
    }

    private static FAMenuFlyout OpenDownloadMenu(EditorSettingsPage page, OptionsDisplayItem row)
    {
        DropDownButton button = DownloadButton(row);
        var menu = (FAMenuFlyout)button.Flyout!;
        menu.ShowAt(button);
        HeadlessTestHelpers.Render(3);
        return menu;
    }

    private static string FirstDownloadDestination(
        EditorSettingsPageViewModel viewModel,
        SharedMediaRowViewModel row
    ) => viewModel.GetDownloadDestinations(row)[0];

    private static GitInstallationLocator CreateLocator(string gitPath) =>
        new(new VersionControlConfig { GitExecutablePath = { Value = gitPath } });

    private static OptionsDisplayItem Row(EditorSettingsPage page, string name)
    {
        HeadlessTestHelpers.Render(3);
        return page.GetVisualDescendants()
            .OfType<OptionsDisplayItem>()
            .Single(row => row.DataContext is SharedMediaFolderRowViewModel item && item.Name == name);
    }

    private static Button MoreButton(OptionsDisplayItem row)
    {
        row.BringIntoView();
        HeadlessTestHelpers.Render();
        return row.ActionButton!.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button.Flyout is FAMenuFlyout && button is not DropDownButton);
    }
}
