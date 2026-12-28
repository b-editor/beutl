using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// A menu that lies around a row of icons, which stays beside the pointer.
[TestFixture]
public class IconRowMenuTests
{
    private static readonly string[][] s_groups = [["A1", "A2"], ["B1", "B2", "B3"], ["C1"]];

    // The groups are 50, 30 and 20 high, a separator 3, the row 40 and the padding at either end 4, 157 in all.
    [TestCase(0, 157, 0)]
    [TestCase(157, 157, 0)]
    [TestCase(157, 156, 3, Description = "above when it does not fit below")]
    [TestCase(120, 120, 1, Description = "on both sides when it fits on neither")]
    [TestCase(130, 27, 2)]
    [TestCase(30, 60, 0, Description = "where there is more room when it fits in no way")]
    [TestCase(60, 30, 3)]
    public void The_groups_are_put_where_there_is_room(double above, double below, int groupsAbove)
    {
        var layout = new IconRowMenuLayout(4, 40, 3, [50, 30, 20]);

        Assert.That(layout.CountGroupsAbove(new PointerRoom(above, below)), Is.EqualTo(groupsAbove));
    }

    [Test]
    public void The_pointer_is_at_the_side_of_the_row_that_has_no_items()
    {
        var layout = new IconRowMenuLayout(4, 40, 3, [50, 30, 20]);

        Assert.That(new[] { 0, 1, 2, 3 }.Select(layout.GetExtent),
            Is.EqualTo(new[] { (0, 157), (97, 60), (130, 27), (157d, 0d) }));
    }

    [AvaloniaTest]
    public void The_nearest_group_stays_beside_the_row_on_either_side_of_the_pointer()
    {
        using var host = new Host(height: 700);

        host.RightClick(20);
        Assert.Multiple(() =>
        {
            Assert.That(host.Texts, Is.EqualTo(new[] { "row", "-", "A1", "A2", "-", "B1", "B2", "B3", "-", "C1" }));
            Assert.That(host.MenuBounds.Top, Is.EqualTo(20).Within(1));
        });

        host.RightClick(680);
        Assert.Multiple(() =>
        {
            Assert.That(host.Texts, Is.EqualTo(new[] { "C1", "-", "B1", "B2", "B3", "-", "A1", "A2", "-", "row" }));
            Assert.That(host.MenuBounds.Bottom, Is.EqualTo(680).Within(1));
        });
    }

    [AvaloniaTest]
    public void Without_room_for_all_groups_on_one_side_they_are_on_both()
    {
        using var host = new Host(height: 330);

        host.RightClick(180);

        Rect row = host.BoundsOf(host.Row);
        Assert.Multiple(() =>
        {
            Assert.That(host.Texts, Is.EqualTo(new[] { "A1", "A2", "-", "row", "-", "B1", "B2", "B3", "-", "C1" }));
            Assert.That(row.Bottom, Is.EqualTo(180).Within(1));
            Assert.That(host.MenuBounds.Top, Is.GreaterThanOrEqualTo(0));
            Assert.That(host.MenuBounds.Bottom, Is.LessThanOrEqualTo(330));
        });
    }

    [AvaloniaTest]
    public void Hidden_items_and_groups_are_left_out_until_they_are_wanted_again()
    {
        using var host = new Host(height: 700);
        host.Item("A2").IsVisible = false;
        host.Item("C1").IsVisible = false;
        foreach (string text in s_groups[1])
            host.Item(text).IsVisible = false;

        host.RightClick(20);
        Assert.That(host.Texts, Is.EqualTo(new[] { "row", "-", "A1" }));

        host.Item("B2").IsVisible = true;
        host.RightClick(680);
        Assert.That(host.Texts, Is.EqualTo(new[] { "B2", "-", "A1", "-", "row" }));
        Assert.That(host.MenuBounds.Bottom, Is.EqualTo(680).Within(1));
    }

    [AvaloniaTest]
    public void An_icon_acts_as_an_item_does_and_a_dimmed_one_keeps_its_place()
    {
        using var host = new Host(height: 700);
        var clicked = new List<string?>();
        foreach (MenuIconRowItem icon in host.Row.Items)
            icon.Click += (_, _) => clicked.Add(icon.Text);
        host.Row.Items[1].IsEnabled = false;

        host.RightClick(20);
        Assert.That(host.Row.Items.Select(icon => icon.Bounds.Width), Is.All.EqualTo(host.Row.Items[0].Bounds.Width).And.All.GreaterThanOrEqualTo(40));
        HeadlessTestHelpers.Click(host.Row.Items[1], move: true, ticks: 3);
        Assert.That(host.Flyout.IsOpen, Is.True);
        Assert.That(clicked, Is.Empty);

        HeadlessTestHelpers.Click(host.Row.Items[2], move: true, ticks: 3);
        Assert.That(host.Flyout.IsOpen, Is.False);
        Assert.That(clicked, Is.EqualTo(new[] { "Third" }));
    }

    [AvaloniaTest]
    public void The_keys_go_through_the_row_sideways_and_past_it_up_and_down()
    {
        using var host = new Host(height: 700);
        host.Row.Items[1].IsEnabled = false;
        host.RightClick(20);

        Assert.That(host.Press(Key.Right), Is.EqualTo("Third"), "a dimmed icon is passed over");
        Assert.That(host.Press(Key.Right), Is.EqualTo("First"));
        Assert.That(host.Press(Key.Left), Is.EqualTo("Third"));
        Assert.That(host.Press(Key.Down), Is.EqualTo("A1"));
        Assert.That(host.Press(Key.Down), Is.EqualTo("A2"));
        Assert.That(host.Press(Key.Down), Is.EqualTo("B1"));
        Assert.That(host.Press(Key.Up), Is.EqualTo("A2"));
        Assert.That(host.Press(Key.Up), Is.EqualTo("A1"));
        Assert.That(host.Press(Key.Up), Is.EqualTo("First"));
        Assert.That(host.Press(Key.Up), Is.EqualTo("C1"), "up from the first item leads to the last");
    }

    [AvaloniaTest]
    public void An_icon_names_itself_in_a_tooltip()
    {
        var gesture = new KeyGesture(Key.D, KeyModifiers.Control);
        var icon = new MenuIconRowItem { Text = "Duplicate" };
        Assert.That(ToolTip.GetTip(icon), Is.EqualTo("Duplicate"));

        icon.InputGesture = gesture;
        Assert.That(ToolTip.GetTip(icon), Is.EqualTo($"Duplicate ({gesture.ToString("p", null)})"));

        icon.Description = "Duplicate below";
        Assert.That(ToolTip.GetTip(icon), Is.EqualTo($"Duplicate below ({gesture.ToString("p", null)})"));
        Assert.That(Avalonia.Automation.AutomationProperties.GetName(icon), Is.EqualTo("Duplicate"));
    }

    private sealed class Host : IDisposable
    {
        private readonly Border _target;
        private readonly Window _window;

        public Host(double height)
        {
            Flyout = new IconRowMenuFlyout();
            Flyout.Items.Add(Row);
            foreach (string[] group in s_groups)
            {
                Flyout.Items.Add(new FAMenuFlyoutSeparator());
                foreach (string text in group)
                {
                    var item = new FAMenuFlyoutItem { Text = text };
                    _items.Add(text, item);
                    Flyout.Items.Add(item);
                }
            }

            _target = new Border { Background = Brushes.Gray, ContextFlyout = Flyout };
            _window = new Window { Content = _target, Width = 500, Height = height };
            _window.Show();
            HeadlessTestHelpers.Render();
        }

        private readonly Dictionary<string, FAMenuFlyoutItem> _items = [];

        public IconRowMenuFlyout Flyout { get; }

        public MenuIconRow Row { get; } = new()
        {
            Items =
            {
                new MenuIconRowItem { Text = "First", IconSource = new FAPathIconSource() },
                new MenuIconRowItem { Text = "Second", IconSource = new FAPathIconSource() },
                new MenuIconRowItem { Text = "Third", IconSource = new FAPathIconSource() }
            }
        };

        public IEnumerable<string?> Texts => Flyout.Items.Cast<object>().Select(item => item switch
        {
            MenuIconRow => "row",
            FAMenuFlyoutItem { Text: var text } => text,
            _ => "-"
        });

        public Rect MenuBounds => BoundsOf((Control)Flyout.Popup.Child!);

        public FAMenuFlyoutItem Item(string text) => _items[text];

        public Rect BoundsOf(Control control)
            => new(control.TranslatePoint(default, TopLevel.GetTopLevel(_target)!)!.Value, control.Bounds.Size);

        public void RightClick(double y)
        {
            Flyout.Hide();
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Click(_target, new Point(100, y), MouseButton.Right, move: true, ticks: 5);
            Assert.That(Flyout.IsOpen, Is.True);
        }

        // Gives the text of the item that has the focus afterwards.
        public string? Press(Key key)
        {
            TopLevel topLevel = TopLevel.GetTopLevel(Flyout.Popup.Child!)!;
            topLevel.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
            topLevel.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
            HeadlessTestHelpers.Render();
            return (topLevel.FocusManager!.GetFocusedElement() as FAMenuFlyoutItem)?.Text;
        }

        public void Dispose()
        {
            Flyout.Hide();
            _window.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
