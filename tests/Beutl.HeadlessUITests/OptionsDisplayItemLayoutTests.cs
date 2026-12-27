using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class OptionsDisplayItemLayoutTests
{
    [AvaloniaTest]
    [TestCase(180)]
    [TestCase(220)]
    [TestCase(249)]
    public void Stacked_inputs_fit_below_their_minimum_width_and_restore_the_binding(int width)
    {
        using var minimum = new System.Reactive.Subjects.BehaviorSubject<double>(250);
        var input = new TextBox { Text = "A setting being edited" };
        using var binding = input.Bind(Control.MinWidthProperty, minimum);
        var row = new OptionsDisplayItem
        {
            Header = "Automatically scroll the timeline during playback",
            Description = "Choose how the timeline follows the playback position.",
            ActionButton = input,
            Icon = new FASymbolIcon { Symbol = FASymbol.Settings },
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
        };
        var window = new Window
        {
            Content = row,
            Width = 640,
            Height = 500,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            input.Focus();
            input.CaretIndex = 7;
            window.Width = width;
            HeadlessTestHelpers.Render(3);
            AssertContained(input, row);
            Assert.That(input.Bounds.Width, Is.LessThan(width));
            Assert.That(input.IsFocused, Is.True);
            Assert.That(input.CaretIndex, Is.EqualTo(7));
            minimum.OnNext(280);
            window.Width = 640;
            HeadlessTestHelpers.Render(3);
            Assert.That(input.MinWidth, Is.EqualTo(280));
            AssertContained(input, row);
            window.Width = width;
            HeadlessTestHelpers.Render(3);
            var replacement = new TextBox { MinWidth = 250 };
            row.ActionButton = replacement;
            HeadlessTestHelpers.Render(3);
            Assert.That(input.MinWidth, Is.EqualTo(280));
            AssertContained(replacement, row);
        }
        finally { window.Close(); }
        Assert.That(input.Text, Is.EqualTo("A setting being edited"));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Wide_actions_stack_on_resize_without_recreating_the_input(bool icon)
    {
        var input = new TextBox { MinWidth = 250, Text = "A setting being edited" };
        var row = new OptionsDisplayItem
        {
            Header = "Automatically scroll the timeline during playback",
            Description = "Choose how the timeline follows the current playback position while editing a scene.",
            ActionButton = input,
            Icon = icon ? new FASymbolIcon { Symbol = FASymbol.Settings } : null
        };
        var window = new Window
        {
            Content = row,
            Width = 640,
            Height = 220,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        row.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            StackPanel text = Part<StackPanel>(row, "TextHost");
            ContentPresenter action = Part<ContentPresenter>(row, "ActionHost");
            Assert.That(action.Bounds.Top, Is.LessThan(text.Bounds.Bottom));
            input.Focus(NavigationMethod.Tab);
            input.CaretIndex = 7;

            window.Width = 320;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(action.Bounds.Top, Is.GreaterThanOrEqualTo(text.Bounds.Bottom + 8));
                Assert.That(text.Bounds.Width, Is.GreaterThanOrEqualTo(200));
                Assert.That(row.Bounds.Height, Is.LessThan(220));
                Assert.That(input.IsFocused, Is.True);
                Assert.That(input.CaretIndex, Is.EqualTo(7));
                Assert.That(input.Text, Is.EqualTo("A setting being edited"));
            });
            AssertContained(input, row);

            window.Width = 640;
            HeadlessTestHelpers.Render();
            Assert.That(action.Bounds.Top, Is.LessThan(text.Bounds.Bottom));
            AssertContained(input, row);

            // A small action fits beside the long text when there is no icon column.
            window.Width = 320;
            row.ActionButton = new Button { Content = "Reset" };
            HeadlessTestHelpers.Render();
            Assert.That(action.Bounds.Top >= text.Bounds.Bottom, Is.EqualTo(icon));

            // Short labels need less space and can stay beside the action even with an icon.
            row.Header = "Setting";
            row.Description = null;
            HeadlessTestHelpers.Render();
            Assert.That(action.Bounds.Top, Is.LessThan(text.Bounds.Bottom));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task Settings_pages_adapt_to_navigation_and_keep_actions_inside_rows()
    {
        await TestReset.ResetShellAsync();
        using var model = TestShell.MainViewModel.CreateSettingsDialog();
        var dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = model;
        dialog.Width = 800;
        dialog.Height = 700;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            model.GoToBrowserSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            var frame = dialog.FindControl<FAFrame>("frame")!;
            var nav = dialog.FindControl<FANavigationView>("nav")!;
            nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Left;
            foreach (bool open in new[] { true, false, true })
            {
                nav.IsPaneOpen = open;
                HeadlessTestHelpers.Render(3);
                CheckRows((Control)frame.Content!);
            }

            (Type Page, object Context)[] splitPages =
            [
                (typeof(EditorSettingsPage), model.Editor),
                (typeof(PreviewSettingsPage), model.Preview),
                (typeof(PerformanceSettingsPage), model.Performance),
                (typeof(VersionControlSettingsPage), model.VersionControl),
            ];
            foreach ((Type page, object context) in splitPages)
            {
                frame.Navigate(page, context, new FASuppressNavigationTransitionInfo());
                HeadlessTestHelpers.Render(3);
                CheckRows((Control)frame.Content!);
            }

            nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Auto;
            dialog.Width = 480;
            nav.IsPaneOpen = false;
            HeadlessTestHelpers.Render(3);
            CheckRows((Control)frame.Content!);

            frame.Navigate(typeof(ViewSettingsPage), model.View, new FASuppressNavigationTransitionInfo());
            HeadlessTestHelpers.Render(3);
            CheckRows((Control)frame.Content!);
        }
        finally { dialog.Close(); }

        static void CheckRows(Control page)
        {
            OptionsDisplayItem[] rows = page.GetVisualDescendants().OfType<OptionsDisplayItem>().ToArray();
            Assert.That(rows, Is.Not.Empty);
            // A row hidden on this platform, such as the Windows-only display peak, has no layout to check.
            foreach (OptionsDisplayItem row in rows)
            {
                if (!row.IsEffectivelyVisible || row.ActionButton is not { IsVisible: true } button)
                    continue;

                StackPanel text = Part<StackPanel>(row, "TextHost");
                if (row.Description is string { Length: > 0 })
                    Assert.That(text.Bounds.Width, Is.GreaterThanOrEqualTo(120), $"Description width for {row.Header}");
                AssertContained(button, row);
            }
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Stacked_rows_preserve_expand_and_navigation_actions(bool grouped)
    {
        var expandedContent = new TextBox { Text = "Expanded setting" };
        var row = new OptionsDisplayItem
        {
            Header = "A long setting heading",
            Description = "Description of the setting",
            ActionButton = new TextBox { MinWidth = 250 },
            Expands = true,
            Content = expandedContent,
            ContentTransition = null
        };
        Control content = grouped
            ? new Border { Classes = { "options-group" }, Child = new StackPanel { Children = { row } } }
            : row;
        var window = new Window { Content = content, Width = 320, Height = 220 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Border separator = Part<Border>(row, "ExpandedSeparator");
            Assert.That(separator.IsVisible, Is.False);
            ClickHeading();
            Assert.That(row.IsExpanded, Is.True);
            ContentPresenter expanded = Part<ContentPresenter>(row, "ExpandedContentPresenter");
            Assert.That(expanded.IsVisible, Is.True);
            Assert.That(separator.IsVisible, Is.EqualTo(grouped));
            if (grouped)
            {
                Assert.That(Part<Border>(row, "LayoutRoot").BorderThickness, Is.EqualTo(default(Thickness)));
                Assert.That(expanded.BorderThickness, Is.EqualTo(default(Thickness)), "Expanding a grouped row must not add another frame.");
                Assert.That(separator.Bounds.Top, Is.EqualTo(Part<Border>(row, "LayoutRoot").Bounds.Bottom));
                Assert.That(separator.Bounds.Height, Is.EqualTo(1));
                Assert.That(expanded.Bounds.Top, Is.EqualTo(separator.Bounds.Bottom));
                AssertContained(row.ActionButton, row);
            }
            ClickHeading();
            Assert.That(row.IsExpanded, Is.False);
            Assert.That(separator.IsVisible, Is.False);
            row.Expands = false;
            row.Navigates = true;
            int requests = 0;
            row.NavigationRequested += (_, _) => requests++;
            ClickHeading();
            Assert.That(requests, Is.EqualTo(1));

            void ClickHeading()
            {
                Point point = Part<StackPanel>(row, "TextHost").TranslatePoint(new Point(10, 10), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                HeadlessTestHelpers.Render();
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Only_headers_with_an_action_react_to_hover_and_press(bool grouped, bool light)
    {
        var toggle = new ToggleSwitch { IsChecked = false };
        var row = new OptionsDisplayItem { Header = "Editable setting", ActionButton = toggle, ContentTransition = null };
        var container = new Border { Child = row, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        if (grouped) container.Classes.Add("options-group");
        var window = new Window
        {
            Content = container,
            Width = 640,
            Height = 220,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Border header = Part<Border>(row, "LayoutRoot");
            header.Transitions = null;
            window.MouseMove(new Point(639, 219));
            HeadlessTestHelpers.Render();
            var background = header.Background;
            var borderBrush = header.BorderBrush;

            Point heading = header.TranslatePoint(new Point(10, 10), window)!.Value;
            window.MouseMove(heading);
            AssertUnchanged();
            window.MouseDown(heading, MouseButton.Left);
            AssertUnchanged();
            window.MouseUp(heading, MouseButton.Left);
            Assert.That(toggle.IsChecked, Is.False);
            HeadlessTestHelpers.Click(toggle, move: true);
            Assert.That(toggle.IsChecked, Is.True);
            AssertUnchanged();

            var input = new TextBox { MinWidth = 150, Text = "Initial" };
            row.ActionButton = input;
            HeadlessTestHelpers.Render();
            HeadlessTestHelpers.Click(input, move: true);
            Assert.That(input.IsFocused, Is.True);
            AssertUnchanged();

            int buttonClicks = 0;
            var button = new Button { Content = "Action" };
            button.Click += (_, _) => buttonClicks++;
            row.ActionButton = button;
            HeadlessTestHelpers.Render();
            HeadlessTestHelpers.Click(button, move: true);
            Assert.That(buttonClicks, Is.EqualTo(1));
            AssertUnchanged();

            row.Expands = true;
            window.MouseMove(heading);
            HeadlessTestHelpers.Render();
            Assert.That(header.Background, Is.Not.EqualTo(background));
            var hoverBackground = header.Background;
            window.MouseDown(heading, MouseButton.Left);
            HeadlessTestHelpers.Render();
            Assert.That(header.Background, Is.Not.EqualTo(hoverBackground));
            window.MouseUp(heading, MouseButton.Left);
            Assert.That(row.IsExpanded, Is.True);

            // Revoking clickability during a press cancels the pending header action.
            window.MouseDown(heading, MouseButton.Left);
            row.Clickable = false;
            window.MouseUp(heading, MouseButton.Left);
            Assert.That(row.IsExpanded, Is.True);
            AssertUnchanged();

            row.Expands = false;
            row.Navigates = true;
            row.Clickable = true;
            int navigationRequests = 0;
            row.NavigationRequested += (_, _) => navigationRequests++;
            HeadlessTestHelpers.Click(header, new Point(10, 10), move: true);
            Assert.That(navigationRequests, Is.EqualTo(1));
            Assert.That(header.Background, Is.Not.EqualTo(background));
            row.Navigates = false;
            AssertUnchanged();

            void AssertUnchanged()
            {
                HeadlessTestHelpers.Render();
                Assert.That(header.Background, Is.EqualTo(background));
                Assert.That(header.BorderBrush, Is.EqualTo(borderBrush));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void A_header_accessory_follows_the_header_and_keeps_the_row_height()
    {
        // A badge and a small button, as the Settings dialog puts on a row for settings sync.
        var accessory = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Margin = new Thickness(8, 0, 0, 0),
            Spacing = 6,
            Children =
            {
                new StatusLabel { Text = "Per environment" },
                new Button { Width = 24, Height = 18, Padding = default },
            },
        };
        var row = new OptionsDisplayItem
        {
            Header = "Seek on click",
            Description = "Moves the playhead to where the timeline is clicked.",
            ActionButton = new ToggleSwitch(),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
        };
        var window = new Window { Content = row, Width = 640, Height = 220, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ContentPresenter host = Part<ContentPresenter>(row, "HeaderAccessoryHost");
            StackPanel text = Part<StackPanel>(row, "TextHost");
            Control header = Part<OptionsDisplayItemHeaderPanel>(row, "HeaderHost").Children[0];
            double height = row.Bounds.Height;
            Assert.Multiple(() =>
            {
                Assert.That(host.IsVisible, Is.False);
                Assert.That(text.Children[0], Is.SameAs(header.Parent));
            });

            row.HeaderAccessory = accessory;
            HeadlessTestHelpers.Render();
            Point headerEnd = header.TranslatePoint(new Point(header.Bounds.Width, header.Bounds.Height / 2), row)!.Value;
            Point accessoryStart = accessory.TranslatePoint(new Point(0, accessory.Bounds.Height / 2), row)!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(host.IsVisible, Is.True);
                Assert.That(row.Bounds.Height, Is.EqualTo(height), "Showing the accessory must not move the rows below.");
                Assert.That(accessoryStart.X, Is.EqualTo(headerEnd.X + 8).Within(0.5), "Right after the header.");
                Assert.That(accessoryStart.Y, Is.EqualTo(headerEnd.Y).Within(1), "On the header's line.");
            });
            AssertContained(accessory, row);

            // A header that fills the line wraps to leave the accessory its place: the accessory stays right of the
            // header, on its first line, and never gets a line of its own.
            window.Width = 330;
            row.Header = "Seek to the position that is clicked on the timeline";
            HeadlessTestHelpers.Render(3);
            var wrapped = new Rect(header.TranslatePoint(default, row)!.Value, header.Bounds.Size);
            var beside = new Rect(accessory.TranslatePoint(default, row)!.Value, accessory.Bounds.Size);
            Assert.Multiple(() =>
            {
                Assert.That(wrapped.Height, Is.GreaterThan(beside.Height * 1.5), "The header wrapped.");
                Assert.That(beside.Left, Is.EqualTo(wrapped.Right + 8).Within(0.5), "Right after the header.");
                Assert.That(beside.Top, Is.GreaterThanOrEqualTo(wrapped.Top - 0.5), "On the header's first line.");
                Assert.That(beside.Bottom, Is.LessThan(wrapped.Top + wrapped.Height / 2 + 2), "On the header's first line.");
            });
            AssertContained(accessory, row);
            AssertContained(row.ActionButton!, row);

            window.Width = 640;
            row.Header = "Seek on click";
            row.HeaderAccessory = null;
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(host.IsVisible, Is.False);
                Assert.That(row.Bounds.Height, Is.EqualTo(height));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void An_input_beside_a_taller_text_keeps_its_height_and_stands_in_the_middle()
    {
        var input = new NumericUpDown { MinWidth = 250, Value = 50 };
        var row = new OptionsDisplayItem
        {
            Header = "Warn about large media",
            Description = "Warns before a commit of media that is this large or larger without Git LFS, which makes every clone of the repository slow.",
            ActionButton = input,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
        };
        var alone = new NumericUpDown { MinWidth = 250, Value = 50, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        var window = new Window
        {
            Content = new StackPanel { Children = { row, alone } },
            Width = 640,
            Height = 300,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            StackPanel text = Part<StackPanel>(row, "TextHost");
            Assert.Multiple(() =>
            {
                Assert.That(text.Bounds.Height, Is.GreaterThan(alone.Bounds.Height + 8), "the text is the taller one");
                Assert.That(input.Bounds.Height, Is.EqualTo(alone.Bounds.Height));
                Assert.That(HeadlessTestHelpers.Center(input, row).Y, Is.EqualTo(HeadlessTestHelpers.Center(text, row).Y).Within(1));
            });
        }
        finally { window.Close(); }
    }

    private static T Part<T>(OptionsDisplayItem row, string name) where T : Control =>
        row.GetVisualDescendants().OfType<T>().First(x => x.Name == name);

    private static void AssertContained(Control control, OptionsDisplayItem row)
    {
        Point point = control.TranslatePoint(default, row)!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(point.X, Is.GreaterThanOrEqualTo(0), $"Left edge for {row.Header}");
            Assert.That(point.X + control.Bounds.Width, Is.LessThanOrEqualTo(row.Bounds.Width + 0.001), $"Right edge for {row.Header}");
            Assert.That(point.Y + control.Bounds.Height, Is.LessThanOrEqualTo(row.Bounds.Height + 0.001), $"Bottom edge for {row.Header}");
        });
    }
}
