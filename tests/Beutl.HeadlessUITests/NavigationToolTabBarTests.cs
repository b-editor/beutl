using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class NavigationToolTabBarTests
{
    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(640)]
    public async Task Navigation_keeps_selection_menus_and_narrow_width_access(int width)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("navigation-bars");
        using var library = new LibraryTabViewModel(TestShell.FontManager, TestShell.Library, TestShell.Configuration.EditorConfig);
        var originalModes = library.LibraryTabDisplayModes.ToArray();
        var libraryView = new LibraryTabView { DataContext = library };
        var window = new Window
        {
            Content = libraryView,
            Width = width,
            Height = 480,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            TabStrip libraryStrip = libraryView.FindControl<TabStrip>("tabStrip")!;
            var libraryItems = libraryStrip.Items.Cast<TabStripItem>().ToArray();
            // The names are small where they would not all fit.
            bool compact = libraryStrip.Classes.Contains("compact");
            Assert.That(compact, Is.EqualTo(width == 320));
            CheckItems(libraryItems, compact);
            Assert.That(libraryView.FindControl<ToolTabBar>("ToolBar")!.Bounds.Height, Is.EqualTo(38));

            HeadlessTestHelpers.Click(libraryItems[0]);
            Assert.That(libraryView.FindControl<Carousel>("carousel")!.SelectedIndex, Is.Zero);
            CheckItems(libraryItems, compact);
            libraryItems[0].Focus();
            PressRight();
            Assert.That(libraryStrip.SelectedIndex, Is.EqualTo(1));
            CheckItems(libraryItems, compact);

            // A right click on the row of tabs opens the menu of the tabs to show.
            Border tabs = libraryView.FindControl<Border>("Tabs")!;
            Point rowEnd = tabs.TranslatePoint(new Point(tabs.Bounds.Width - 4, tabs.Bounds.Height / 2), window)!.Value;
            window.MouseDown(rowEnd, MouseButton.Right);
            window.MouseUp(rowEnd, MouseButton.Right);
            HeadlessTestHelpers.Render();
            var menu = (FAMenuFlyout)tabs.ContextFlyout!;
            Assert.That(menu.IsOpen, Is.True);
            var nodesMenuItem = menu.ItemsSource!.Cast<FAToggleMenuFlyoutItem>().Last();
            // Nodes is the last tab, in the menu and in the strip.
            bool nodesWereVisible = libraryItems[^1].IsVisible;
            HeadlessTestHelpers.Click(nodesMenuItem);
            Assert.That(libraryItems[^1].IsVisible, Is.EqualTo(!nodesWereVisible));
            menu.Hide();

            foreach (string key in library.LibraryTabDisplayModes.Keys.ToArray())
                library.LibraryTabDisplayModes[key] = LibraryTabDisplayMode.Show;
            window.Width = 200;
            HeadlessTestHelpers.Render();
            ScrollViewer scroll = libraryView.FindControl<ScrollViewer>("TabScroll")!;
            Assert.That(scroll.Extent.Width, Is.GreaterThan(scroll.Viewport.Width));
            double offset = scroll.Offset.X;
            Point scrollCenter = scroll.TranslatePoint(new Point(20, 16), window)!.Value;
            window.MouseWheel(scrollCenter, new Vector(0, -30));
            HeadlessTestHelpers.Render();
            Assert.That(scroll.Offset.X, Is.GreaterThan(offset));
            Button viewMode = libraryView.FindControl<Button>("ViewModeButton")!;
            Point viewModePosition = viewMode.TranslatePoint(default, window)!.Value;
            Assert.That(viewModePosition.X + viewMode.Bounds.Width, Is.LessThanOrEqualTo(window.Bounds.Width + 1));
        }
        finally
        {
            window.Close();
            foreach (var entry in originalModes)
                library.LibraryTabDisplayModes[entry.Key] = entry.Value;
        }

        void PressRight()
        {
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            HeadlessTestHelpers.Render();
        }
    }

    // Every tab says its name, smaller in a narrow pane.
    private static void CheckItems(IEnumerable<TabStripItem> items, bool compact)
    {
        foreach (TabStripItem item in items.Where(item => item.IsVisible))
        {
            var title = (string)item.Content!;
            TextBlock label = item.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == title);
            Assert.Multiple(() =>
            {
                Assert.That(title, Is.Not.Empty);
                Assert.That(label.IsEffectivelyVisible, Is.True);
                Assert.That(item.FontWeight, Is.EqualTo(FontWeight.Normal));
                Assert.That(label.FontWeight, Is.EqualTo(FontWeight.Normal));
                Assert.That(item.Padding, Is.EqualTo(compact ? new Thickness(3.5, 3) : new Thickness(7, 3)));
                if (compact)
                    Assert.That(label.FontSize, Is.EqualTo(12));
            });
        }
    }
}
