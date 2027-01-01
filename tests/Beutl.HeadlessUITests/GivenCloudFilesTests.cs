using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Language;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// A drag of a cloud file to another application leaves its copy, which only the settings show (#6496).
[TestFixture]
public sealed class GivenCloudFilesTests
{
    [SetUp]
    [TearDown]
    public void Clear()
    {
        if (Directory.Exists(GivenCloudFiles.Folder)) Directory.Delete(GivenCloudFiles.Folder, recursive: true);
    }

    [AvaloniaTest]
    public async Task The_performance_page_shows_their_size_and_deletes_them()
    {
        string[] given = [Give("clip.mp4", 3 * 1024 * 1024), Give(Path.Combine("folder", ".hidden.png"), 512 * 1024)];
        string dragged = GivenCloudFiles.BeginDrag();
        Write(Path.Combine(dragged, "still going.mp4"), 1024);
        // Nothing behind a link that another application made there is counted or deleted. Windows lets only some users make one.
        string outside = Directory.CreateTempSubdirectory("beutl-outside").FullName;
        Write(Path.Combine(outside, "own.mp4"), 1024 * 1024);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Path.Combine(given[0], "link"), outside);
            Directory.CreateSymbolicLink(Path.Combine(GivenCloudFiles.Folder, "link"), outside);
        }

        try
        {
            await ShowPageAsync(async (dialog, page) =>
            {
                OptionsDisplayItem row = page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                    .Single(item => item.Header as string == SettingsStrings.GivenCloudFiles);
                Button delete = page.FindControl<Button>("DeleteGivenCloudFiles")!;
                await HeadlessTestHelpers.WaitUntilAsync(() => row.IsEffectivelyVisible && delete.IsEffectivelyEnabled);
                page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    row.GetVisualDescendants().OfType<TextBlock>().Any(text => text is { Text: "3.5 MB", Bounds.Width: > 0 }), TimeSpan.FromSeconds(10));
                HeadlessCapture.SaveIfRequested(dialog, "given-cloud-files", "row");

                HeadlessTestHelpers.Click(delete, ticks: 3);
                await HeadlessTestHelpers.WaitUntilAsync(() => Question(dialog) is not null);
                Assert.That(((TextBlock)Question(dialog)!.Content!).Text, Does.Contain("2 (3.5 MB)"));
                HeadlessCapture.SaveIfRequested(dialog, "given-cloud-files", "question");
                Question(dialog)!.Hide(FAContentDialogResult.Primary);

                await HeadlessTestHelpers.WaitUntilAsync(() => !row.IsEffectivelyVisible);
                Assert.That(given.Select(Directory.Exists), Is.All.False);
                Assert.That(Directory.GetFiles(dragged), Has.Length.EqualTo(1), "A drag that is still going on keeps its files.");
                Assert.That(Directory.GetFiles(outside), Has.Length.EqualTo(1), "What is behind a link stays.");
            });
        }
        finally
        {
            GivenCloudFiles.EndDrag(dragged);
            Directory.Delete(outside, recursive: true);
        }
    }

    private static FAContentDialog? Question(Window window) => window.GetVisualDescendants().OfType<FAContentDialog>().SingleOrDefault();

    private static string Give(string name, int length)
    {
        string folder = GivenCloudFiles.BeginDrag();
        Write(Path.Combine(folder, name), length);
        GivenCloudFiles.EndDrag(folder);
        return folder;
    }

    private static void Write(string path, int length)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
    }

    private static async Task ShowPageAsync(Func<Window, PerformanceSettingsPage, Task> use)
    {
        await TestReset.ResetShellAsync();
        string? gpu = TestShell.Configuration.GraphicsConfig.SelectedGpuName.Value;
        var viewModel = TestShell.MainViewModel.CreateSettingsDialog();
        var dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            dialog.Show();
            var nav = dialog.FindControl<FANavigationView>("nav")!;
            var frame = dialog.FindControl<FAFrame>("frame")!;
            nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Left;
            nav.IsPaneOpen = true;
            HeadlessTestHelpers.Render(3);
            FANavigationViewItem item = nav.MenuItemsSource!.OfType<FANavigationViewItem>()
                .Single(item => Equals(item.Tag, typeof(PerformanceSettingsPage)));
            HeadlessTestHelpers.Click(item, ticks: 3);
            await HeadlessTestHelpers.WaitUntilAsync(() => frame.Content is PerformanceSettingsPage);
            await use(dialog, (PerformanceSettingsPage)frame.Content!);
        }
        finally
        {
            dialog.Close();
            viewModel.Dispose();
            TestShell.Configuration.GraphicsConfig.SelectedGpuName.Value = gpu;
        }
    }
}
