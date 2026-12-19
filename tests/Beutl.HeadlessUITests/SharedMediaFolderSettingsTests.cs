using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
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
