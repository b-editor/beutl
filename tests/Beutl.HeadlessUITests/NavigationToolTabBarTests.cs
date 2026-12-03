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

    // Clicks the control once it (and any sibling tabs in its TabStrip) are drawn within 2 px of their
    // layout bounds: a click lands where things are drawn, and wrapped tabs moving between rows on a narrow
    // WrapPanel can otherwise fly across the target's center during MouseDown's pre-click render tick (#5225).
    private static async Task ClickWhereDrawn(Control control)
    {
        TopLevel top = TopLevel.GetTopLevel(control)!;
        TabStrip? strip = control.FindAncestorOfType<TabStrip>();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            if (!IsDrawnAtLayout(control))
                return false;

            if (strip is not null)
            {
                foreach (TabStripItem sibling in strip.GetLogicalDescendants().OfType<TabStripItem>())
                {
                    if (sibling.IsVisible && sibling.Bounds is { Width: > 4, Height: > 4 } && !IsDrawnAtLayout(sibling))
                        return false;
                }
            }

            return true;
        }, message: "The control is not drawn where it is laid out.");
        HeadlessTestHelpers.Click(control);

        bool IsDrawnAtLayout(Control target)
        {
            double midX = target.Bounds.Width / 2;
            double midY = target.Bounds.Height / 2;
            double insetX = Math.Min(4, midX / 2);
            double insetY = Math.Min(4, midY / 2);
            return HitsAt(target, HeadlessTestHelpers.Center(target, top))
                && HitsLocal(target, new Point(insetX, midY))
                && HitsLocal(target, new Point(target.Bounds.Width - insetX, midY))
                && HitsLocal(target, new Point(midX, insetY))
                && HitsLocal(target, new Point(midX, target.Bounds.Height - insetY));
        }

        bool HitsLocal(Control target, Point local)
            => target.TranslatePoint(local, top) is { } point && HitsAt(target, point);

        bool HitsAt(Control target, Point point)
            => top.InputHitTest(point) is Visual hit
               && (hit == target || target.IsVisualAncestorOf(hit));
    }

    [AvaloniaTest]
    public async Task Pressing_and_releasing_after_tab_shift_keeps_the_pressed_section_selected()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("navigation-release-shift");
        await using AiWorkspaceViewModel workspace = TestShell.MainViewModel.CreateAiWorkspaceViewModel(editor);
        var aiView = new AiWorkspaceView { DataContext = workspace };
        var window = new Window
        {
            Content = aiView,
            Width = 640,
            Height = 480,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            TabStrip aiStrip = aiView.FindControl<TabStrip>("SectionStrip")!;
            TabStripItem[] items = aiStrip.GetLogicalDescendants().OfType<TabStripItem>().ToArray();

            // Make section 0's label much wider than section 1's so collapsing section 0 on press
            // shifts a later tab directly under the press point regardless of locale.
            items[0].GetLogicalDescendants().OfType<TextBlock>().Single().Text = "Long initial section label";
            items[1].GetLogicalDescendants().OfType<TextBlock>().Single().Text = "B";
            HeadlessTestHelpers.Render();

            // Select section 0 first and let layout settle.
            await ClickWhereDrawn(items[0]);
            Assert.That(workspace.SelectedSection.Value, Is.SameAs(workspace.Sections[0]));

            // Press on section 1, then wait until the shrinking section 0 slides another tab under the press point.
            Point pressPoint = HeadlessTestHelpers.Center(items[1], window);
            window.MouseDown(pressPoint, MouseButton.Left);
            Assert.That(workspace.SelectedSection.Value, Is.SameAs(workspace.Sections[1]));

            TabStripItem? releaseTab = null;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                releaseTab = (window.InputHitTest(pressPoint) as Visual)?.FindAncestorOfType<TabStripItem>(includeSelf: true);
                return releaseTab is not null && !ReferenceEquals(releaseTab, items[1]);
            }, message: "Another tab did not slide under the release point after selecting section 1.");
            Assert.That(releaseTab, Is.Not.Null.And.Not.SameAs(items[1]));

            // Releasing at the same coordinate must not hijack selection onto the tab that slid underneath.
            window.MouseUp(pressPoint, MouseButton.Left);
            HeadlessTestHelpers.Render();
            Assert.That(workspace.SelectedSection.Value, Is.SameAs(workspace.Sections[1]));
        }
        finally
        {
            window.Close();
        }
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
