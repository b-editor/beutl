using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;

using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Beutl.Testing.Headless;

using FluentAvalonia.UI.Controls;

using Reactive.Bindings;

using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.HeadlessUITests;

// The picker lists its items like the library tab: as tiles or as rows, under the headings of their sections.
[TestFixture]
public class LibraryItemPickerTileTests
{
    private static readonly PickerSection s_first = new(0, "First", "What comes first");
    private static readonly PickerSection s_second = new(1, "Second");

    private static (Window Window, LibraryItemPickerFlyoutPresenter Presenter) Show(
        bool canShowTiles, bool showTiles, IEnumerable<PinnableLibraryItem>? items = null)
    {
        items ??= Enumerable.Range(0, 7).Select(i => new PinnableLibraryItem($"Item {i}", false, i));
        var collection = new ReactiveCollection<PinnableLibraryItem>();
        foreach (PinnableLibraryItem item in items)
        {
            collection.Add(item);
        }

        var presenter = new LibraryItemPickerFlyoutPresenter
        {
            HasSections = collection.Any(item => item.Section != null),
            Items = collection,
            HasPictures = canShowTiles,
            CanShowTiles = canShowTiles,
            ShowTiles = showTiles,
        };
        var window = new Window { Width = 480, Height = 640, Content = presenter };
        window.Show();
        presenter.FocusInitialElement();
        HeadlessTestHelpers.Render(3);
        return (window, presenter);
    }

    private static IEnumerable<PinnableLibraryItem> Sectioned(int first, int second, params int[] pinned)
        => Enumerable.Range(0, first + second)
            .Select(i => new PinnableLibraryItem($"Item {i}", pinned.Contains(i), i) { Section = i < first ? s_first : s_second });

    private static ListBox Find(LibraryItemPickerFlyoutPresenter presenter, string name)
        => presenter.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == name);

    private static ListBox Shown(LibraryItemPickerFlyoutPresenter presenter)
        => presenter.GetVisualDescendants().OfType<ListBox>().Single(list => list.IsEffectivelyVisible);

    private static Button TilesButton(LibraryItemPickerFlyoutPresenter presenter)
        => presenter.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ShowTilesButton");

    private static Button[] Headings(LibraryItemPickerFlyoutPresenter presenter)
        => [.. Shown(presenter).ItemsPanelRoot!.GetVisualChildren().OfType<Button>()];

    private static double Top(Visual visual, LibraryItemPickerFlyoutPresenter presenter)
        => visual.TranslatePoint(default, Shown(presenter))!.Value.Y;

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        HeadlessTestHelpers.Render();
    }

    // The items are of 5 in rows of 3, and of 4 more below the next heading.
    [TestCase(Key.Down, -1, 0)]
    [TestCase(Key.Right, 2, 3)]
    [TestCase(Key.Right, 8, 8)]
    [TestCase(Key.Left, 5, 4)]
    [TestCase(Key.Left, 0, 0)]
    [TestCase(Key.Down, 0, 3)]
    [TestCase(Key.Down, 2, 4)]
    [TestCase(Key.Down, 3, 5)]
    [TestCase(Key.Down, 4, 6)]
    [TestCase(Key.Down, 7, 8)]
    [TestCase(Key.Down, 8, 8)]
    [TestCase(Key.Up, 8, 5)]
    [TestCase(Key.Up, 6, 4)]
    [TestCase(Key.Up, 7, 4)]
    [TestCase(Key.Up, 5, 3)]
    [TestCase(Key.Up, 4, 1)]
    [TestCase(Key.Up, 1, 1)]
    public void The_arrow_keys_go_by_tile_and_by_row_across_the_headings(Key key, int from, int to)
    {
        PickerItemGroup[] groups = [new(s_first, "First", 0, 5), new(s_second, "Second", 5, 4)];

        Assert.That(PickerListNavigation.GetNextInGrid(key, from, 9, 3, groups), Is.EqualTo(to));
    }

    [AvaloniaTest]
    public void The_arrow_keys_in_the_search_field_move_through_the_tiles_until_something_is_typed()
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, showTiles: true);
        try
        {
            ListBox tiles = Find(presenter, "PART_TileListBox");
            Assert.Multiple(() =>
            {
                Assert.That(Shown(presenter), Is.SameAs(tiles));
                Assert.That(((PickerItemsPanel)tiles.ItemsPanelRoot!).Columns, Is.EqualTo(3));
                Assert.That(window.FocusManager!.GetFocusedElement(), Is.InstanceOf<TextBox>());
                Assert.That(tiles.SelectedIndex, Is.EqualTo(-1), "Nothing is highlighted before a key is pressed.");
            });

            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.That(tiles.SelectedIndex, Is.Zero);
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.That(tiles.SelectedIndex, Is.EqualTo(3));
            Press(window, Key.Right, PhysicalKey.ArrowRight);
            Assert.That(tiles.SelectedIndex, Is.EqualTo(4));

            window.KeyTextInput("a");
            HeadlessTestHelpers.Render();
            Press(window, Key.Left, PhysicalKey.ArrowLeft);
            Assert.That(tiles.SelectedIndex, Is.EqualTo(4), "Left and Right belong to the text.");
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.That(tiles.SelectedIndex, Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Switching_to_the_list_and_back_keeps_the_selection()
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, showTiles: true);
        try
        {
            presenter.SelectedItem = presenter.Items![3];
            HeadlessTestHelpers.Render();
            Button button = TilesButton(presenter);
            Assert.That(AutomationProperties.GetName(button), Is.EqualTo(Strings.Library_ThumbnailView));

            HeadlessTestHelpers.Click(button, move: true, ticks: 2);
            ListBox list = Find(presenter, "PART_ListBox");
            Assert.Multiple(() =>
            {
                Assert.That(Shown(presenter), Is.SameAs(list));
                Assert.That(list.SelectedIndex, Is.EqualTo(3));
                Assert.That(AutomationProperties.GetName(button), Is.EqualTo(Strings.ListView));
            });

            HeadlessTestHelpers.Click(button, move: true, ticks: 2);
            Assert.That(Shown(presenter), Is.SameAs(Find(presenter, "PART_TileListBox")));
            Assert.That(Shown(presenter).SelectedIndex, Is.EqualTo(3));
        }
        finally
        {
            window.Close();
        }
    }

    // An input method needs the focus in the search field.
    [AvaloniaTest]
    [TestCase("ShowTilesButton")]
    [TestCase("ShowAllButton")]
    [TestCase("Tabs")]
    [TestCase("PART_ListBox")]
    public void A_click_leaves_the_focus_in_the_search_field(string part)
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, showTiles: false);
        try
        {
            presenter.ShowReferencesTab = true;
            HeadlessTestHelpers.Render(2);
            IInputElement? focused = window.FocusManager!.GetFocusedElement();
            Assert.That(focused, Is.InstanceOf<TextBox>());

            Control control = presenter.GetVisualDescendants().OfType<Control>().Single(control => control.Name == part);
            if (control is TabStrip tabs)
                control = tabs.ContainerFromIndex(1)!;

            HeadlessTestHelpers.Click(control, move: true);

            Assert.That(window.FocusManager!.GetFocusedElement(), Is.SameAs(focused));
            Assert.That((presenter.ShowTiles, presenter.ShowAll, presenter.ShowReferences),
                Is.EqualTo((part == "ShowTilesButton", part == "ShowAllButton", part == "Tabs")));
        }
        finally
        {
            window.Close();
        }
    }

    // Otherwise the item looks selected and Enter does not take it.
    [AvaloniaTest]
    public void Going_to_the_references_and_back_leaves_nothing_highlighted()
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, showTiles: true);
        try
        {
            presenter.ShowReferencesTab = true;
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.That(presenter.SelectedItem, Is.SameAs(presenter.Items![0]));

            Press(window, Key.Tab, PhysicalKey.Tab);
            Press(window, Key.Tab, PhysicalKey.Tab);
            Assert.That((presenter.ShowReferences, presenter.SelectedItem, Shown(presenter).SelectedItem), Is.EqualTo((false, (object?)null, (object?)null)));

            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.That(presenter.SelectedItem, Is.SameAs(presenter.Items![0]));
        }
        finally
        {
            window.Close();
        }
    }

    // Other pickers, such as one of audio effects or fonts, keep their list and no tile button.
    [AvaloniaTest]
    public void A_picker_without_thumbnails_stays_a_list()
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: false, showTiles: true);
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(Shown(presenter), Is.SameAs(Find(presenter, "PART_ListBox")));
                Assert.That(TilesButton(presenter).IsEffectivelyVisible, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void A_click_on_an_item_picks_it_but_not_one_on_its_pin(bool tiles)
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, tiles, Sectioned(5, 4));
        try
        {
            var pinned = new List<PinnableLibraryItem>();
            int picks = 0;
            presenter.Pinned += pinned.Add;
            presenter.ItemClicked += () => picks++;
            Control item = Shown(presenter).ContainerFromIndex(1)!;
            Button pin = item.GetVisualDescendants().OfType<Button>().Single();
            Assert.That(pin.IsEffectivelyVisible, Is.False);

            window.MouseMove(HeadlessTestHelpers.Center(item, window));
            HeadlessTestHelpers.Render();
            HeadlessTestHelpers.Click(pin);
            Assert.That((pinned.Single().DisplayName, picks), Is.EqualTo(("Item 1", 0)));

            HeadlessTestHelpers.Click(item);
            Assert.That((presenter.SelectedItem?.DisplayName, picks), Is.EqualTo(("Item 1", 1)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void The_pinned_items_come_first_and_stay_in_their_sections(bool tiles)
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, tiles, Sectioned(5, 4, 1, 6));
        try
        {
            Button[] headings = Headings(presenter);
            ListBox list = Shown(presenter);
            Assert.Multiple(() =>
            {
                Assert.That(headings.Select(heading => heading.Content), Is.EqualTo(new[] { Strings.NewToolTab_Pinned, "First", "Second" }));
                Assert.That(headings.Select(ToolTip.GetTip), Is.EqualTo(new[] { null, "What comes first", null }));
                Assert.That(presenter.ListedItems!.Select(item => item.UserData), Is.EqualTo(new[] { 1, 6, 0, 1, 2, 3, 4, 5, 6, 7, 8 }));
            });

            // The second of the same item does not go back to the first.
            for (int i = 0; i < 4; i++)
                Press(window, tiles ? Key.Right : Key.Down, tiles ? PhysicalKey.ArrowRight : PhysicalKey.ArrowDown);

            Assert.That((list.SelectedIndex, presenter.SelectedItem?.UserData), Is.EqualTo((3, (object)1)));
            Press(window, tiles ? Key.Right : Key.Down, tiles ? PhysicalKey.ArrowRight : PhysicalKey.ArrowDown);
            Assert.That((list.SelectedIndex, presenter.SelectedItem?.UserData), Is.EqualTo((4, (object)2)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void The_heading_of_a_section_stays_at_the_top_until_the_next_one_comes(bool tiles)
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, tiles, Sectioned(20, 40));
        try
        {
            Button[] headings = Headings(presenter);
            ListBox list = Shown(presenter);
            var scroll = (ScrollViewer)list.Scroll!;
            double top = Top(headings[0], presenter);

            scroll.Offset = new Vector(0, 50);
            HeadlessTestHelpers.Render(2);
            Control first = list.ContainerFromIndex(0)!;
            Assert.Multiple(() =>
            {
                Assert.That(Top(headings[0], presenter), Is.EqualTo(top).Within(0.1));
                Assert.That(Top(first, presenter) + first.Clip!.Bounds.Y, Is.EqualTo(28).Within(0.1), "An item does not show behind the heading.");
                Assert.That(list.ContainerFromIndex(15)!.Clip, Is.Null);
            });

            // The next heading pushes it out.
            scroll.Offset = new Vector(0, 50 + Top(headings[1], presenter) - top - 10);
            HeadlessTestHelpers.Render(2);
            Assert.That(Top(headings[1], presenter) - Top(headings[0], presenter), Is.EqualTo(28).Within(0.1));

            scroll.Offset = default;
            HeadlessTestHelpers.Render(2);
            Assert.That(first.Clip, Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void An_item_that_the_keys_go_up_to_is_not_behind_the_heading()
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, showTiles: true, Sectioned(20, 40));
        try
        {
            ListBox list = Shown(presenter);
            for (int i = 0; i < 12; i++)
                Press(window, Key.Down, PhysicalKey.ArrowDown);

            for (int i = 0; i < 6; i++)
            {
                Press(window, Key.Up, PhysicalKey.ArrowUp);
                Assert.That(Top(list.ContainerFromIndex(list.SelectedIndex)!, presenter), Is.GreaterThanOrEqualTo(27.9));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_heading_opens_a_menu_that_goes_to_another_section()
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, showTiles: true, Sectioned(20, 40));
        try
        {
            Button[] headings = Headings(presenter);
            double top = Top(headings[0], presenter);

            HeadlessTestHelpers.Click(headings[0], move: true);
            HeadlessTestHelpers.Render(3);
            FARadioMenuFlyoutItem[] items = [.. window.GetVisualDescendants().OfType<FARadioMenuFlyoutItem>()];
            Assert.That(items.Select(item => (item.Text, item.IsChecked)), Is.EqualTo(new[] { ("First", true), ("Second", false) }));

            HeadlessTestHelpers.Click(items[1]);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return Math.Abs(Top(headings[1], presenter) - top) < 1;
            }, message: "The menu did not scroll to the section.");
            Assert.That(window.FocusManager!.GetFocusedElement(), Is.InstanceOf<TextBox>());
        }
        finally
        {
            window.Close();
        }
    }

    // The pin adds a row above what is in view.
    [AvaloniaTest]
    public void Pinning_an_item_keeps_what_is_in_view_in_its_place()
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, showTiles: true, Sectioned(20, 40));
        try
        {
            ReactiveCollection<PinnableLibraryItem> collection = presenter.Items!;
            presenter.Pinned += item => collection[collection.IndexOf(item)] =
                new PinnableLibraryItem(item.DisplayName, true, item.UserData) { Section = item.Section };
            ListBox list = Shown(presenter);
            ((ScrollViewer)list.Scroll!).Offset = new Vector(0, 200);
            HeadlessTestHelpers.Render(2);
            Control tile = list.ContainerFromIndex(10)!;
            double top = Top(tile, presenter);

            window.MouseMove(HeadlessTestHelpers.Center(tile, window));
            HeadlessTestHelpers.Render();
            HeadlessTestHelpers.Click(tile.GetVisualDescendants().OfType<Button>().Single(), ticks: 2);

            Assert.That(Headings(presenter), Has.Length.EqualTo(3));
            Assert.That(Top(list.ContainerFromIndex(11)!, presenter), Is.EqualTo(top).Within(0.1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void The_icons_of_the_head_are_as_far_from_the_left_edge_as_from_the_right_one()
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(canShowTiles: true, showTiles: true);
        try
        {
            window.KeyTextInput("a");
            HeadlessTestHelpers.Render(2);
            Rect[] icons =
            [
                .. presenter.GetVisualDescendants().OfType<Panel>().Single(panel => panel.Name == "DragArea")
                    .GetVisualDescendants().OfType<FluentIcon>().Where(icon => icon.IsEffectivelyVisible)
                    .Select(icon => new Rect(icon.TranslatePoint(default, presenter)!.Value, icon.Bounds.Size))
                    .OrderBy(bounds => bounds.X)
            ];

            Assert.Multiple(() =>
            {
                Assert.That(icons[0].X, Is.EqualTo(presenter.Bounds.Width - icons[^1].Right));
                Assert.That(icons.Skip(2).Zip(icons.Skip(1), (next, icon) => next.Center.X - icon.Center.X), Is.All.EqualTo(28));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The mark of a pinned item turns into the button under the pointer.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void The_pin_stays_where_it_is_under_the_pointer(bool tiles)
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(
            canShowTiles: true, tiles, [new PinnableLibraryItem("Blur", true, 0), new PinnableLibraryItem("Sharpen", true, 1)]);
        try
        {
            Control item = Shown(presenter).ContainerFromIndex(1)!;
            Point before = PinCenter();
            window.MouseMove(HeadlessTestHelpers.Center(item, window));
            HeadlessTestHelpers.Render(2);

            Assert.That(PinCenter(), Is.EqualTo(before));

            Point PinCenter() => HeadlessTestHelpers.Center(
                item.GetVisualDescendants().OfType<FluentIcon>().Single(icon => icon.IsEffectivelyVisible && icon.Icon == Icon.Pin), item);
        }
        finally
        {
            window.Close();
        }
    }

    // What has no picture, such as an effect that needs a file, has an icon in its place.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void An_item_without_a_picture_has_its_icon(bool tiles)
    {
        (Window window, LibraryItemPickerFlyoutPresenter presenter) = Show(
            canShowTiles: true, tiles, [new PinnableLibraryItem("LUT", false, 0) { Icon = Icon.Color }, new PinnableLibraryItem("Blur", false, 1)]);
        try
        {
            ListBox list = Shown(presenter);
            Assert.That(
                Enumerable.Range(0, 2).Select(i => list.ContainerFromIndex(i)!.GetVisualDescendants().OfType<FluentIcon>()
                    .Where(icon => icon.IsEffectivelyVisible).Select(icon => icon.Icon)),
                Is.EqualTo(new[] { new[] { Icon.Color }, [] }));
        }
        finally
        {
            window.Close();
        }
    }
}
