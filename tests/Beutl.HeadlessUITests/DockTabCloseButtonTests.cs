using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Extensibility;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class DockTabCloseButtonTests
{
    private static ToolTabStripItem TabFor(Visual root, IDockable dockable)
    {
        return root.GetVisualDescendants()
            .OfType<ToolTabStripItem>()
            .Single(item => ReferenceEquals(item.DataContext, dockable));
    }

    private static Button CloseButtonOf(ToolTabStripItem tab)
    {
        return tab.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PART_TabCloseButton");
    }

    private static Border TitleOf(ToolTabStripItem tab)
    {
        return tab.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_TabTitleHost");
    }

    [AvaloniaTest]
    public async Task Close_button_appears_on_selected_hover_without_changing_the_tab_width_and_fades_the_title()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-tab-close-hover");

        var view = new EditView { DataContext = editor };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 700,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            IToolDock leftDock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
            IDockable first = leftDock.VisibleDockables![0];
            ToolTabStripItem tab = TabFor(view, first);
            Button close = CloseButtonOf(tab);
            Border title = TitleOf(tab);
            double widthBefore = tab.Bounds.Width;

            Assert.Multiple(() =>
            {
                Assert.That(first.CanClose, Is.True);
                Assert.That(close.IsVisible, Is.True);
                Assert.That(close.Opacity, Is.EqualTo(0));
                Assert.That(close.IsHitTestVisible, Is.False);
                Assert.That(title.OpacityMask, Is.Null);
            });

            IDockable second = leftDock.VisibleDockables[1];
            ToolTabStripItem secondTab = TabFor(view, second);
            Button secondClose = CloseButtonOf(secondTab);

            window.MouseMove(HeadlessTestHelpers.Center(secondTab, window));
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(second.CanClose, Is.True);
                Assert.That(tab.IsSelected, Is.True);
                Assert.That(leftDock.ActiveDockable, Is.SameAs(first));
                Assert.That(secondTab.IsSelected, Is.False);
                Assert.That(secondTab.IsPointerOver, Is.True);
                Assert.That(secondClose.IsVisible, Is.True);
                Assert.That(secondClose.Opacity, Is.EqualTo(0));
                Assert.That(secondClose.IsHitTestVisible, Is.False);
                Assert.That(TitleOf(secondTab).OpacityMask, Is.Null);
            });

            DockTabAddButtonTests.AssertFadesInOnHover(close, tab, window);

            Point? closeRight = close.TranslatePoint(new Point(close.Bounds.Width, 0), tab);
            Point? titleRight = title.TranslatePoint(new Point(title.Bounds.Width, 0), tab);
            Assert.Multiple(() =>
            {
                Assert.That(close.Opacity, Is.EqualTo(1));
                Assert.That(close.IsHitTestVisible, Is.True);
                Assert.That(close.Bounds.Width, Is.EqualTo(20));
                Assert.That(tab.Bounds.Width, Is.EqualTo(widthBefore));
                Assert.That(closeRight!.Value.X, Is.EqualTo(titleRight!.Value.X).Within(0.5));
                Assert.That(title.OpacityMask, Is.InstanceOf<ILinearGradientBrush>());
            });

            window.MouseMove(new Point(1, window.Bounds.Height - 1));
            HeadlessTestHelpers.Settle();

            await DockTabAddButtonTests.UntilOpacity(close, 0);
            Assert.That(close.IsHitTestVisible, Is.False);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return title.OpacityMask is null;
                },
                message: "The title did not become whole again."
            );

            Assert.That(close.Focus(NavigationMethod.Tab), Is.True);
            HeadlessTestHelpers.Settle();

            await DockTabAddButtonTests.UntilOpacity(close, 1);
            Assert.Multiple(() =>
            {
                Assert.That(close.Opacity, Is.EqualTo(1), "Keyboard focus reveals the close button.");
                Assert.That(close.IsHitTestVisible, Is.True);
                Assert.That(title.OpacityMask, Is.InstanceOf<ILinearGradientBrush>());
            });

            window.MouseMove(new Point(1, window.Bounds.Height - 1));
            window.MouseDown(new Point(1, window.Bounds.Height - 1), MouseButton.Left);
            window.MouseUp(new Point(1, window.Bounds.Height - 1), MouseButton.Left);
            HeadlessTestHelpers.Settle();

            IToolDock playerDock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Player)!;
            IDockable player = playerDock.VisibleDockables!.Single(d => !d.CanClose);
            ToolTabStripItem playerTab = TabFor(view, player);
            window.MouseMove(HeadlessTestHelpers.Center(playerTab, window));
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(CloseButtonOf(playerTab).IsVisible, Is.False);
                Assert.That(TitleOf(playerTab).OpacityMask, Is.Null);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A title is at its brightest while its tab is hovered. The end of it, which the close button hides, comes back only once
    // it has dimmed: no frame on the way out is brighter anywhere than the tab was hovered or than it rests.
    [AvaloniaTest]
    public async Task The_title_does_not_flash_as_the_pointer_leaves()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-tab-title-flash");
        var view = new EditView { DataContext = editor };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 700,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            IToolDock leftDock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
            ToolTabStripItem tab = TabFor(view, leftDock.VisibleDockables![0]);
            Point corner = tab.TranslatePoint(default, window)!.Value;
            var area = new PixelRect((int)corner.X, (int)corner.Y, (int)tab.Bounds.Width, (int)tab.Bounds.Height);
            using var clock = new FrameClock(window);

            window.MouseMove(HeadlessTestHelpers.Center(tab, window));
            clock.Advance(TimeSpan.FromMilliseconds(300));
            int[] hovered = Brightness();
            window.MouseMove(new Point(window.Bounds.Width - 1, window.Bounds.Height - 1));
            List<int[]> frames = [];
            for (int i = 0; i < 20; i++)
            {
                clock.NextFrame();
                frames.Add(Brightness());
            }

            int[] resting = frames[^1];
            Assert.That(resting.Sum(), Is.Not.EqualTo(hovered.Sum()), "The tab looks the same hovered and not.");
            for (int i = 0; i < frames.Count; i++)
            {
                // Text is antialiased a little differently while the title is drawn through its mask. An end that comes back at
                // once is 64 levels over.
                int over = frames[i].Select((value, at) => value - Math.Max(hovered[at], resting[at])).Max();
                Assert.That(over, Is.LessThanOrEqualTo(16), $"frame {i + 1} after the pointer left");
            }

            int[] Brightness()
            {
                (byte[] pixels, int rowBytes, _) = HeadlessTestHelpers.CaptureFramePixels(window);
                var brightness = new int[area.Width * area.Height];
                for (int y = 0; y < area.Height; y++)
                {
                    for (int x = 0; x < area.Width; x++)
                    {
                        int at = ((area.Y + y) * rowBytes) + ((area.X + x) * 4);
                        brightness[(y * area.Width) + x] = (pixels[at] + pixels[at + 1] + pixels[at + 2]) / 3;
                    }
                }

                return brightness;
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(0, 2)]
    [TestCase(1, 2)]
    [TestCase(0, 3)]
    [TestCase(2, 3)]
    public async Task Clicking_the_close_button_closes_the_tab_and_shrinks_the_header(int tabIndex, int initialCount)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(
            $"dock-tab-close-click-{tabIndex}-{initialCount}"
        );

        var view = new EditView { DataContext = editor };
        var window = new Window
        {
            Content = view,
            Width = 1600,
            Height = 700,
            RequestedThemeVariant = ThemeVariant.Dark,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            IToolDock leftDock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
            while (leftDock.VisibleDockables!.Count < initialCount)
                editor.DockHost.Factory.OpenNewToolTab(leftDock);
            int countBefore = leftDock.VisibleDockables!.Count;
            Assert.That(countBefore, Is.GreaterThan(1));
            IDockable target = leftDock.VisibleDockables[tabIndex];
            leftDock.ActiveDockable = target;
            HeadlessTestHelpers.Render();
            ToolTabStripItem tab = TabFor(view, target);
            Button close = CloseButtonOf(tab);

            window.MouseMove(HeadlessTestHelpers.Center(tab, window));
            HeadlessTestHelpers.Settle();
            Point closeCenter = HeadlessTestHelpers.Center(close, window);
            window.MouseMove(closeCenter);
            HeadlessTestHelpers.Settle();
            window.MouseDown(closeCenter, MouseButton.Left);
            window.MouseUp(closeCenter, MouseButton.Left);
            HeadlessTestHelpers.Settle();
            FrameClock.SkipMotion(window);

            ToolTabStripItem remainingTab = TabFor(view, leftDock.VisibleDockables[^1]);
            ToolControl control = remainingTab.GetVisualAncestors().OfType<ToolControl>().First();
            Border addButtonBorder = control
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(border => border.Name == "PART_AddButtonBorder");
            double tabRight = remainingTab.TranslatePoint(new Point(remainingTab.Bounds.Width, 0), control)!.Value.X;
            double addButtonLeft = addButtonBorder.TranslatePoint(default, control)!.Value.X;

            HeadlessCapture.SaveIfRequested(
                window,
                nameof(DockTabCloseButtonTests),
                $"after-closing-tab-{tabIndex}-of-{initialCount}"
            );

            Assert.Multiple(() =>
            {
                Assert.That(leftDock.VisibleDockables, Has.Count.EqualTo(countBefore - 1));
                Assert.That(leftDock.VisibleDockables, Does.Not.Contain(target));
                Assert.That(TabFor(view, leftDock.ActiveDockable!).IsSelected, Is.True);
                Assert.That(
                    addButtonLeft,
                    Is.EqualTo(tabRight).Within(0.5),
                    "The add button must follow the remaining tab without retaining the closed tab's width."
                );
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
