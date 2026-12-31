using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Moq;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class FileBrowserSharedMediaFolderTests
{
    [AvaloniaTest]
    public async Task File_browser_menu_registers_a_folder_in_one_click_and_is_not_offered_for_a_file()
    {
        string work = Directory.CreateTempSubdirectory("beutl-filebrowser-shared-").FullName;
        try
        {
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            string file = Path.Combine(work, "clip.txt");
            File.WriteAllText(file, "clip");
            var config = new EditorConfig();
            using var host = new SharedMediaFolderService(config);
            Mock<IEditorContext> context = TestShell.CreateEditorContextMock();
            context.Setup(service => service.GetService(typeof(ISharedMediaFolderHost))).Returns(host);
            using var viewModel = new FileBrowserTabViewModel(context.Object);
            var view = new FileBrowserTabView { DataContext = viewModel };
            var window = new Window { Content = view, Width = 500, Height = 420 };
            using var notifications = new NotificationCapture(TestShell.Notifications);
            try
            {
                viewModel.ViewMode.Value = FileBrowserViewMode.List;
                viewModel.RootPath.Value = work;
                window.Show();
                HeadlessTestHelpers.Render(3);

                FileSystemItemViewModel folderItem = viewModel.Items.Single(item => item.FullPath == footage);
                FAMenuFlyout menu = view.OpenMenu(view.FindEntry(folderItem));
                FAToggleMenuFlyoutItem folderAction = menu.Items.OfType<FAToggleMenuFlyoutItem>()
                    .Single(item => Equals(item.Tag, "SharedMediaFolder"));
                Assert.Multiple(() =>
                {
                    Assert.That(folderAction.IsVisible, Is.True);
                    Assert.That(folderAction.Text, Is.EqualTo(Strings.UseAsSharedMediaFolder));
                    Assert.That(folderAction.IsChecked, Is.False);
                    Assert.That(folderAction.IsEnabled, Is.True);
                });

                folderAction.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                HeadlessTestHelpers.Settle();
                Assert.Multiple(() =>
                {
                    Assert.That(config.SharedMediaFolders["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(footage)));
                    Notification notification = notifications.All.Single();
                    Assert.That(notification.Type, Is.EqualTo(NotificationType.Information));
                    Assert.That(notification.Message, Is.EqualTo(string.Format(Strings.SharedMediaFolderAdded, "footage")));
                });

                menu.Hide();
                HeadlessTestHelpers.Render(3);
                menu = view.OpenMenu(view.FindEntry(folderItem));
                folderAction = menu.Items.OfType<FAToggleMenuFlyoutItem>()
                    .Single(item => Equals(item.Tag, "SharedMediaFolder"));
                Assert.Multiple(() =>
                {
                    Assert.That(folderAction.Text, Is.EqualTo(string.Format(Strings.SharedMediaFolderIs, "footage")));
                    Assert.That(folderAction.IsChecked, Is.True);
                    Assert.That(folderAction.IsEnabled, Is.False);
                });
                menu.Hide();
                HeadlessTestHelpers.Render(3);

                FileSystemItemViewModel fileItem = viewModel.Items.Single(item => item.FullPath == file);
                menu = view.OpenMenu(view.FindEntry(fileItem));
                Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().Any(item => Equals(item.Tag, "SharedMediaFolder")), Is.False);
                Assert.That(viewModel.UseAsSharedMediaFolder(fileItem), Is.False);
                Assert.That(config.SharedMediaFolders.Keys, Is.EquivalentTo(new[] { "footage" }));
                menu.Hide();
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
}
