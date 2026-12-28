using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Beutl.Controls;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.DockLayoutTab.ViewModels;
using Beutl.Editor.Components.DockLayoutTab.Views;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Editor.Components.MissingMediaTab.Views;
using Beutl.Editor.Components.ProxiesTab.ViewModels;
using Beutl.Editor.Components.ProxiesTab.Views;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ToolTabBarViewTests
{
    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(640, false)]
    [TestCase(320, true)]
    [TestCase(640, true)]
    public async Task BarsStayAlignedAndActionsWorkAcrossViewStates(int width, bool light)
    {
        (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("tool-tab-bars");
        // The folder the project was created in, beside the project's own folder.
        string root = Path.GetDirectoryName(Path.GetDirectoryName(project.Uri!.LocalPath))!;

        using var files = new FileBrowserTabViewModel(editor);
        using var layouts = new DockLayoutViewModel(editor, new DockLayoutPresetService(Path.Combine(root, "layouts.json")));
        using var proxies = new ProxiesTabViewModel(editor);
        using var missing = new MissingMediaViewModel(editor);
        var fileView = new FileBrowserTabView { DataContext = files };
        var layoutView = new DockLayoutView { DataContext = layouts };
        var proxyView = new ProxiesTabView { DataContext = proxies };
        var missingView = new MissingMediaView { DataContext = missing };
        var window = new Window
        {
            Width = width,
            Height = 500,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark
        };
        // Keep timer-driven tooltip overlays from intercepting the toolbar clicks.
        ToolTip.SetServiceEnabled(window, false);
        double? barHeight = null;
        try
        {
            window.Content = fileView;
            window.Show();
            CheckBar(fileView, "files-home");

            string folder = Path.Combine(root, "media", "a-long-folder-name-to-exercise-breadcrumb-overflow");
            Directory.CreateDirectory(folder);
            files.RootPath.Value = folder;
            HeadlessTestHelpers.Settle();
            Assert.That(files.IsHomeView.Value, Is.False);
            CheckBar(fileView, "files-folder");
            FileBrowserViewMode previousMode = files.ViewMode.Value;
            Click(fileView.FindControl<Button>("ViewModeButton")!);
            FAMenuFlyoutItem other = fileView.OpenedMenu!.Items.OfType<FAMenuFlyoutItem>()
                .First(item => item.Tag is FileBrowserViewMode mode && mode != previousMode);
            HeadlessTestHelpers.Click(other, move: true);
            Assert.That(files.ViewMode.Value, Is.EqualTo(other.Tag));
            // The wide tab has the places beside the files, and no button to go back to them.
            Assert.That(fileView.FindControl<Button>("HomeButton")!.IsVisible, Is.EqualTo(width < 600));
            files.ShowPlaces();
            Assert.That(files.IsHomeView.Value, Is.True);
            CheckBar(fileView, "files-places");

            window.Content = layoutView;
            CheckBar(layoutView, "layouts-empty");
            Assert.That(layouts.Save("Editing"), Is.Not.Null);
            CheckBar(layoutView, "layouts-saved");

            window.Content = proxyView;
            CheckBar(proxyView, "proxies");
            var proxyIcon = (FluentIcon)proxyView.FindControl<Button>("RefreshButton")!.Content!;
            window.Content = missingView;
            CheckBar(missingView, "missing-media-empty");
            var repairIcon = (FluentIcon)missingView.FindControl<Button>("RefreshButton")!.Content!;
            Assert.That(proxyIcon.Icon, Is.EqualTo(repairIcon.Icon));
            Assert.That(proxyIcon.FontSize, Is.EqualTo(repairIcon.FontSize));
            Assert.That(proxyIcon.Bounds.Size, Is.EqualTo(repairIcon.Bounds.Size));
            window.Content = proxyView;
            string longSummary = string.Join(" ", Enumerable.Repeat(Strings.ProxyEmptyDescription, 20));
            proxies.ClipSummary.Value = longSummary;
            CheckBar(proxyView, "proxies-long-summary");
            Assert.That(proxies.ClipSummary.Value, Is.EqualTo(longSummary));
            Click(proxyView.FindControl<Button>("RefreshButton")!);
            Assert.That(proxies.ClipSummary.Value, Is.Not.EqualTo(longSummary),
                "refresh must still reach the view model through the shared bar");
        }
        finally { window.Close(); }

        void Click(Button button)
        {
            Point center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            HeadlessTestHelpers.Settle();
        }

        void CheckBar(Control view, string name)
        {
            window.UpdateLayout();
            HeadlessTestHelpers.Render();
            ToolTabBar bar = view.FindControl<ToolTabBar>("ToolBar")!;
            barHeight ??= bar.Bounds.Height;
            Assert.That(bar.Bounds.Height, Is.EqualTo(barHeight.Value), name);
            double rightmostButtonEdge = 0;
            foreach (Button button in bar.GetLogicalDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
            {
                Point position = button.TranslatePoint(default, bar)!.Value;
                rightmostButtonEdge = Math.Max(rightmostButtonEdge, position.X + button.Bounds.Width);
                Assert.Multiple(() =>
                {
                    Assert.That(button.Bounds.Width, Is.GreaterThan(0), name);
                    Assert.That(position.X, Is.GreaterThanOrEqualTo(0), name);
                    Assert.That(position.Y, Is.GreaterThanOrEqualTo(0), name);
                    Assert.That(position.X + button.Bounds.Width, Is.LessThanOrEqualTo(bar.Bounds.Width), name);
                    Assert.That(position.Y + button.Bounds.Height, Is.LessThanOrEqualTo(bar.Bounds.Height), name);
                });
            }
            Assert.That(bar.Bounds.Width - rightmostButtonEdge, Is.EqualTo(bar.Padding.Right),
                $"{name}: actions should align to the shared right padding");
        }
    }
}
