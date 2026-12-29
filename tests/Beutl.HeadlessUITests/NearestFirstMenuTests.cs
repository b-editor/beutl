using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// A menu whose first group is the nearest to the pointer, whichever way it opens.
[TestFixture]
public class NearestFirstMenuTests
{
    private static readonly string[][] s_groups = [["A1", "A2"], ["B1", "B2", "B3"], ["C1"]];

    // The groups are 50, 30 and 20 high, a separator 3, and the padding at either end 4, 114 in all.
    [TestCase(0, 114, 0)]
    [TestCase(114, 114, 0)]
    [TestCase(114, 113, 3, Description = "above when it does not fit below")]
    [TestCase(60, 60, 1, Description = "on both sides when it fits on neither")]
    [TestCase(90, 30, 2)]
    [TestCase(20, 50, 0, Description = "where there is more room when it fits in no way")]
    [TestCase(50, 20, 3)]
    public void The_groups_are_put_where_there_is_room(double above, double below, int groupsAbove)
    {
        var layout = new NearestFirstMenuLayout(4, 3, [50, 30, 20]);

        Assert.That(layout.CountGroupsAbove(new PointerRoom(above, below)), Is.EqualTo(groupsAbove));
    }

    [Test]
    public void The_pointer_is_at_an_end_of_the_menu_or_on_a_separator()
    {
        var layout = new NearestFirstMenuLayout(4, 3, [50, 30, 20]);

        Assert.That(new[] { 0, 1, 2, 3 }.Select(layout.GetExtent),
            Is.EqualTo(new[] { (0, 114), (55.5, 58.5), (88.5, 25.5), (114, 0) }));
    }

    [AvaloniaTest]
    public void The_first_group_is_beside_the_pointer_above_and_below_it()
    {
        using var host = new Host(height: 700);

        host.RightClick(20);
        Assert.Multiple(() =>
        {
            Assert.That(host.Texts, Is.EqualTo(new[] { "A1", "A2", "-", "B1", "B2", "B3", "-", "C1" }));
            Assert.That(host.MenuBounds.Top, Is.EqualTo(20).Within(1));
        });

        host.RightClick(680);
        Assert.Multiple(() =>
        {
            Assert.That(host.Texts, Is.EqualTo(new[] { "C1", "-", "B1", "B2", "B3", "-", "A1", "A2" }));
            Assert.That(host.MenuBounds.Bottom, Is.EqualTo(680).Within(1));
        });
    }

    [AvaloniaTest]
    public void Without_room_for_all_groups_on_one_side_they_are_on_both()
    {
        using var host = new Host(height: 250);

        host.RightClick(100);

        Assert.Multiple(() =>
        {
            Assert.That(host.Texts, Is.EqualTo(new[] { "A1", "A2", "-", "B1", "B2", "B3", "-", "C1" }));
            Assert.That(host.BoundsOf(host.Flyout.Items.OfType<FAMenuFlyoutSeparator>().First()).Center.Y, Is.EqualTo(100).Within(1));
            Assert.That(host.MenuBounds.Top, Is.GreaterThanOrEqualTo(0));
            Assert.That(host.MenuBounds.Bottom, Is.LessThanOrEqualTo(250));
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
        Assert.That(host.Texts, Is.EqualTo(new[] { "A1" }));

        host.Item("B2").IsVisible = true;
        host.RightClick(680);
        Assert.That(host.Texts, Is.EqualTo(new[] { "B2", "-", "A1" }));
        Assert.That(host.MenuBounds.Bottom, Is.EqualTo(680).Within(1));
    }

    private sealed class Host : IDisposable
    {
        private readonly Border _target;
        private readonly Window _window;
        private readonly Dictionary<string, FAMenuFlyoutItem> _items = [];

        public Host(double height)
        {
            foreach (string[] group in s_groups)
            {
                if (_items.Count > 0) Flyout.Items.Add(new FAMenuFlyoutSeparator());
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

        public NearestFirstMenuFlyout Flyout { get; } = new();

        public IEnumerable<string?> Texts => Flyout.Items.Cast<object>().Select(item => item is FAMenuFlyoutItem { Text: var text } ? text : "-");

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

        public void Dispose()
        {
            Flyout.Hide();
            _window.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
