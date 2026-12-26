using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class TabAndTreeMotionTests
{
    [AvaloniaTest]
    public async Task A_selection_moves_the_tabs_after_it_and_fades_the_new_label_in()
    {
        await WithLibraryTab(
            async (view, window) =>
            {
                TabStrip strip = view.FindControl<TabStrip>("tabStrip")!;
                TabStripItem[] tabs = strip.Items.Cast<TabStripItem>().ToArray();
                Button more = view.FindControl<Button>("moreButton")!;
                Control[] after = [.. tabs[1..], more];
                Assert.That(strip.SelectedIndex, Is.EqualTo(2));
                await WaitUntil(
                    () => after.All(ImplicitMotion.IsActive),
                    "The tabs did not start moving with their layout."
                );

                double[] before = after.Select(control => control.Bounds.X).ToArray();
                double narrowing = tabs[2].Bounds.Width;
                strip.SelectedIndex = 0;
                TextBlock label = tabs[0].GetLogicalDescendants().OfType<TextBlock>().Single();
                Assert.That(label.Opacity, Is.LessThan(1), "The new label did not fade in.");
                HeadlessTestHelpers.Render();

                Assert.Multiple(() =>
                {
                    // The tab after the one that widens, and the one that narrows as it moves along, both move.
                    Assert.That(tabs[1].Bounds.X, Is.GreaterThan(before[0]));
                    Assert.That(tabs[2].Bounds.X, Is.GreaterThan(before[1]));
                    Assert.That(tabs[2].Bounds.Width, Is.LessThan(narrowing));
                    Assert.That(
                        after.Where(ImplicitMotion.IsActive),
                        Is.EquivalentTo(after),
                        "A tab jumped to its new place instead of moving."
                    );
                });
                await WaitUntil(() => label.Opacity == 1, "The label did not settle.");
            }
        );
    }

    [AvaloniaTest]
    public async Task A_section_that_a_tab_switches_to_fades_in_as_it_moves_into_place()
    {
        await WithLibraryTab(
            async (view, window) =>
            {
                TabStrip strip = view.FindControl<TabStrip>("tabStrip")!;
                Carousel carousel = view.FindControl<Carousel>("carousel")!;
                var shown = (Control)carousel.SelectedItem!;
                Assert.Multiple(() =>
                {
                    Assert.That(shown.Opacity, Is.EqualTo(1), "The section shown with the tab faded in.");
                    Assert.That(shown.RenderTransform, Is.Null);
                });

                strip.SelectedIndex = 0;
                HeadlessTestHelpers.Render();
                var next = (Control)carousel.SelectedItem!;
                Assert.Multiple(() =>
                {
                    Assert.That(next, Is.Not.SameAs(shown));
                    Assert.That(next.IsVisible, Is.True);
                    Assert.That(next.Opacity, Is.LessThan(1), "The section did not fade in.");
                    Assert.That(
                        next.RenderTransform,
                        Is.InstanceOf<TranslateTransform>(),
                        "The section did not move into place."
                    );
                    Assert.That(shown.IsVisible, Is.False, "The section left behind stayed under the new one.");
                });
                await WaitUntil(() => next.Opacity == 1 && next.RenderTransform is null, "The section did not settle.");

                // A section shown before comes back the same way.
                strip.SelectedIndex = 2;
                HeadlessTestHelpers.Render();
                Assert.Multiple(() =>
                {
                    Assert.That(shown.Opacity, Is.LessThan(1));
                    Assert.That(shown.RenderTransform, Is.InstanceOf<TranslateTransform>());
                    Assert.That(next.IsVisible, Is.False);
                });
                await WaitUntil(
                    () => shown.Opacity == 1 && shown.RenderTransform is null,
                    "The section did not settle."
                );
            }
        );
    }

    [AvaloniaTest]
    public async Task A_tree_node_that_opens_reveals_its_children_and_moves_the_rows_below()
    {
        static TreeViewItem Node(string header, params TreeViewItem[] children)
        {
            var node = new TreeViewItem { Header = header };
            foreach (TreeViewItem child in children)
                node.Items.Add(child);
            return node;
        }

        TreeViewItem opening = Node("Opening", Node("First child"), Node("Second child"));
        TreeViewItem below = Node("Below", Node("Child"));
        TreeViewItem last = Node("Last");
        var tree = new TreeView { Items = { opening, below, last } };
        var window = new Window
        {
            Content = tree,
            Width = 320,
            Height = 480,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            TreeViewItem[] rows = [below, last];
            await WaitUntil(
                () => rows.All(ImplicitMotion.IsActive),
                "The rows did not start moving with their layout."
            );
            ScrollViewer viewer = tree.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.Multiple(() =>
            {
                Assert.That(ImplicitMotion.GetAnimatesClamps(viewer), Is.True);
                Assert.That(ImplicitMotion.GetUnclipsMoves(viewer), Is.True);
            });
            ItemsPresenter children = opening
                .GetVisualDescendants()
                .OfType<ItemsPresenter>()
                .First(presenter => presenter.Name == "PART_ItemsPresenter" && presenter.TemplatedParent == opening);

            double[] before = rows.Select(row => row.Bounds.Y).ToArray();
            opening.IsExpanded = true;
            Assert.Multiple(() =>
            {
                Assert.That(children.IsVisible, Is.True);
                Assert.That(children.Opacity, Is.LessThan(1), "The children did not fade in.");
                Assert.That(
                    children.RenderTransform,
                    Is.InstanceOf<TranslateTransform>(),
                    "The children did not move into place."
                );
            });
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(below.Bounds.Y, Is.GreaterThan(before[0]));
                Assert.That(last.Bounds.Y, Is.GreaterThan(before[1]));
                Assert.That(
                    rows.Where(ImplicitMotion.IsActive),
                    Is.EquivalentTo(rows),
                    "A row jumped down instead of moving."
                );
            });
            await WaitUntil(
                () => children.Opacity == 1 && children.RenderTransform is null,
                "The children did not settle."
            );

            before = rows.Select(row => row.Bounds.Y).ToArray();
            opening.IsExpanded = false;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(children.IsVisible, Is.False, "The children did not hide at once.");
                Assert.That(below.Bounds.Y, Is.LessThan(before[0]));
                Assert.That(
                    rows.Where(ImplicitMotion.IsActive),
                    Is.EquivalentTo(rows),
                    "A row jumped up instead of moving."
                );
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task WithLibraryTab(Func<LibraryTabView, Window, Task> test)
    {
        using var library = new LibraryTabViewModel(
            TestShell.FontManager,
            TestShell.Library,
            TestShell.Configuration.EditorConfig
        );
        KeyValuePair<string, LibraryTabDisplayMode>[] modes = library.LibraryTabDisplayModes.ToArray();
        foreach (string key in library.LibraryTabDisplayModes.Keys.ToArray())
            library.LibraryTabDisplayModes[key] = LibraryTabDisplayMode.Show;
        var view = new LibraryTabView { DataContext = library };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 480,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            await test(view, window);
        }
        finally
        {
            window.Close();
            foreach (KeyValuePair<string, LibraryTabDisplayMode> mode in modes)
                library.LibraryTabDisplayModes[mode.Key] = mode.Value;
        }
    }

    private static Task WaitUntil(Func<bool> condition, string message)
    {
        return HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return condition();
            },
            message: message
        );
    }
}
