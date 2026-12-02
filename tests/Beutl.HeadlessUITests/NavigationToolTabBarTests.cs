using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.AiWorkspaceTab.ViewModels;
using Beutl.Editor.Components.AiWorkspaceTab.Views;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;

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
        await using AiWorkspaceViewModel workspace = TestShell.MainViewModel.CreateAiWorkspaceViewModel(editor);
        var libraryView = new LibraryTabView { DataContext = library };
        var aiView = new AiWorkspaceView { DataContext = workspace };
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
            CheckItems(libraryItems);
            Assert.That(libraryView.FindControl<ToolTabBar>("ToolBar")!.Bounds.Height, Is.EqualTo(38));

            HeadlessTestHelpers.Click(libraryItems[0]);
            Assert.That(libraryView.FindControl<Carousel>("carousel")!.SelectedIndex, Is.Zero);
            CheckItems(libraryItems);
            libraryItems[0].Focus();
            PressRight();
            Assert.That(libraryStrip.SelectedIndex, Is.EqualTo(1));
            CheckItems(libraryItems);

            Button more = libraryView.FindControl<Button>("moreButton")!;
            await ClickWhereDrawn(more);
            var menu = (FAMenuFlyout)more.ContextFlyout!;
            Assert.That(menu.IsOpen, Is.True);
            var nodesMenuItem = menu.ItemsSource!.Cast<FAToggleMenuFlyoutItem>().Last();
            // Nodes is the last section, in the menu and in the strip.
            bool nodesWereVisible = libraryItems[^1].IsVisible;
            HeadlessTestHelpers.Click(nodesMenuItem);
            Assert.That(libraryItems[^1].IsVisible, Is.EqualTo(!nodesWereVisible));
            menu.Hide();

            foreach (string key in library.LibraryTabDisplayModes.Keys.ToArray())
                library.LibraryTabDisplayModes[key] = LibraryTabDisplayMode.Show;
            window.Width = 200;
            HeadlessTestHelpers.Render();
            ScrollViewer scroll = libraryView.FindControl<ScrollViewer>("scroll")!;
            Assert.That(scroll.Extent.Width, Is.GreaterThan(scroll.Viewport.Width));
            Point scrollCenter = scroll.TranslatePoint(new Point(20, 16), window)!.Value;
            window.MouseWheel(scrollCenter, new Vector(0, -30));
            HeadlessTestHelpers.Render();
            Assert.That(scroll.Offset.X, Is.GreaterThan(0));
            Point morePosition = more.TranslatePoint(default, scroll)!.Value;
            Assert.That(morePosition.X + more.Bounds.Width, Is.LessThanOrEqualTo(scroll.Viewport.Width + 1));

            window.Width = width;
            window.Content = aiView;
            HeadlessTestHelpers.Render();
            TabStrip aiStrip = aiView.FindControl<TabStrip>("SectionStrip")!;
            TabStripItem[] AiItems() => aiStrip.GetLogicalDescendants().OfType<TabStripItem>().ToArray();
            Assert.That(AiItems(), Has.Length.EqualTo(workspace.Sections.Count));
            for (int i = 0; i < workspace.Sections.Count; i++)
            {
                await ClickWhereDrawn(AiItems()[i]);
                Assert.That(workspace.SelectedSection.Value, Is.SameAs(workspace.Sections[i]));
                CheckItems(AiItems());
                CheckBounds(aiView, AiItems());
            }
            await ClickWhereDrawn(AiItems()[0]);
            AiItems()[0].Focus();
            PressRight();
            Assert.That(workspace.SelectedSection.Value, Is.SameAs(workspace.Sections[1]));
            CheckItems(AiItems());

            window.Width = 200;
            HeadlessTestHelpers.Render();
            CheckBounds(aiView, AiItems());
            Assert.That(AiItems().Select(item => item.Bounds.Y).Distinct().Count(), Is.GreaterThan(1));

            TextBlock longLabel = AiItems().Single(item => item.IsSelected).GetLogicalDescendants().OfType<TextBlock>().Single();
            longLabel.Text = string.Concat(Enumerable.Repeat("Long translated page name ", 8));
            HeadlessTestHelpers.Render();
            CheckBounds(aiView, AiItems());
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

    // Clicks the control once it is drawn where it is laid out: a click lands where things are drawn, and the tabs that
    // the last selection moved are still on their way there for a moment.
    private static async Task ClickWhereDrawn(Control control)
    {
        TopLevel top = TopLevel.GetTopLevel(control)!;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return top.InputHitTest(HeadlessTestHelpers.Center(control, top)) is Visual hit
                && (hit == control || control.IsVisualAncestorOf(hit));
        }, message: "The control is not drawn where it is laid out.");
        HeadlessTestHelpers.UntilDrawnInPlace(control);
        HeadlessTestHelpers.Click(control);
    }

    private static void CheckItems(IEnumerable<TabStripItem> items)
    {
        foreach (TabStripItem item in items.Where(item => item.IsVisible))
        {
            TextBlock label = item.GetLogicalDescendants().OfType<TextBlock>().Single();
            FluentIcon icon = item.GetLogicalDescendants().OfType<FluentIcon>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(label.IsVisible, Is.EqualTo(item.IsSelected));
                Assert.That(item.FontWeight, Is.EqualTo(FontWeight.Normal));
                Assert.That(label.FontWeight, Is.EqualTo(FontWeight.Normal));
                Assert.That(item.Padding, Is.EqualTo(new Thickness(8, 3)));
                Assert.That(icon.FontSize, Is.EqualTo(16));
                Assert.That(AutomationProperties.GetName(item), Is.EqualTo(label.Text));
                Assert.That(ToolTip.GetTip(item), Is.EqualTo(label.Text));
            });
        }
    }

    private static void CheckBounds(Control view, IEnumerable<TabStripItem> items)
    {
        ToolTabBar bar = view.FindControl<ToolTabBar>("ToolBar")!;
        foreach (TabStripItem item in items)
        {
            Point position = item.TranslatePoint(default, bar)!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(position.X, Is.GreaterThanOrEqualTo(bar.Padding.Left));
                Assert.That(position.Y, Is.GreaterThanOrEqualTo(bar.Padding.Top));
                Assert.That(position.X + item.Bounds.Width, Is.LessThanOrEqualTo(bar.Bounds.Width - bar.Padding.Right));
                Assert.That(position.Y + item.Bounds.Height, Is.LessThanOrEqualTo(bar.Bounds.Height - bar.Padding.Bottom));
            });
        }
    }
}
