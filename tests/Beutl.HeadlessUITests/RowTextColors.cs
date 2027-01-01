using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Testing.Headless;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;

namespace Beutl.HeadlessUITests;

// High contrast fills a row that is selected, pointed at or pressed with the color of the selection, on which only the color of
// the selection's text can be read. Every text and icon that lies on that fill takes it, and otherwise each keeps the color it
// has at all times.
internal static class RowTextColors
{
    public enum RowState
    {
        None,
        Selected,
        PointedAt,
        SelectedAndPointedAt,
        Pressed,
    }

    // The view is opened in high contrast, and the theme changes both ways while it is open.
    public static readonly ThemeVariant[] Themes =
    [
        FluentAvaloniaTheme.HighContrastTheme, ThemeVariant.Light, ThemeVariant.Dark, FluentAvaloniaTheme.HighContrastTheme,
        ThemeVariant.Light,
    ];

    // The rows that the list has realized, in the order of its items.
    public static ListBoxItem[] Rows(ListBox list) =>
        [.. list.GetRealizedContainers().OfType<ListBoxItem>().OrderBy(list.IndexFromContainer)];

    // brush names the resource that a text or icon of a row has at all times, or null for one that takes the color of its row.
    // fills is false for a list whose rows are not filled. grounded marks what lies on a ground of its own, where it only has to
    // be read. isSelectionOver tells, for a list that does something where a row is selected, whether it is through with that.
    public static void AssertColors(
        ListBox list, ListBoxItem[] rows, Func<ListBoxItem, Control, string?> brush,
        bool fills = true, Func<Control, bool>? grounded = null, Func<bool>? isSelectionOver = null)
    {
        Assert.That(rows, Has.Length.GreaterThanOrEqualTo(2), "a row to look at and another one");
        TopLevel topLevel = TopLevel.GetTopLevel(list)!;
        var wrong = new List<string>();
        var measured = new HashSet<string>();
        foreach (ThemeVariant theme in Themes)
        {
            Application.Current!.RequestedThemeVariant = theme;
            HeadlessTestHelpers.Render(2);
            FrameClock.SkipMotion(topLevel);
            bool highContrast = theme == FluentAvaloniaTheme.HighContrastTheme;
            foreach (ListBoxItem row in rows)
            {
                ListBoxItem other = rows.First(item => item != row);
                foreach (RowState state in Enum.GetValues<RowState>())
                {
                    if (!row.IsEffectivelyEnabled && state is not (RowState.None or RowState.Selected))
                        continue;

                    Put(list, row, other, state, isSelectionOver);
                    Check(row, theme, state, highContrast, highContrast && fills && state != RowState.None);
                }
            }
        }

        foreach (ListBoxItem row in rows)
            ((IPseudoClasses)row.Classes).Set(":pressed", false);
        foreach (string line in measured)
            TestContext.Out.WriteLine(line);
        Assert.That(wrong, Is.Empty, string.Join(Environment.NewLine, wrong.Distinct()));

        void Check(ListBoxItem row, ThemeVariant theme, RowState state, bool highContrast, bool filled)
        {
            Control[] marks = Marks(row);
            Assert.That(marks, Is.Not.Empty, $"{theme} {state}");
            Color fill = Ground(topLevel, Presenter(row));
            if (filled && fill != Resource(topLevel, theme, "AccentBrush"))
                wrong.Add($"{theme.Key} {state}: the row is not filled with the color of the selection, but {fill}");

            foreach (Control mark in marks)
            {
                Color color = ColorOf(mark.GetValue(TextElement.ForegroundProperty));
                Color behind = Ground(topLevel, mark);
                string what = $"{Describe(mark)} in '{Name(row)}'";
                if (theme == FluentAvaloniaTheme.HighContrastTheme && state == RowState.SelectedAndPointedAt)
                    measured.Add($"{theme.Key} {state}: fill {fill}, {what} is {color} on {behind}");

                if (mark is FAProgressRing)
                {
                    // The color that FluentAvalonia gives it is that of the window in high contrast.
                    Color ring = Resource(topLevel, theme, !highContrast ? "AccentFillColorDefaultBrush" : filled ? "OnAccentBrush" : "AccentBrush");
                    if (color != ring)
                        wrong.Add($"{theme.Key} {state}: {what} is {color}, not {ring}");
                    if (filled && color == fill)
                        wrong.Add($"{theme.Key} {state}: {what} has the color of the fill, {fill}");
                    continue;
                }

                if (filled && Contrast(color, behind) < 3)
                    wrong.Add($"{theme.Key} {state}: {what} is {color} on {behind}, which can hardly be read");

                if (filled && grounded?.Invoke(mark) == true)
                    continue;

                string key = filled ? "OnAccentBrush" : brush(row, mark) ?? (fills ? RowBrush(state) : "ListBoxForeground");
                Color expected = Resource(topLevel, theme, key);
                if (color != expected)
                    wrong.Add($"{theme.Key} {state}: {what} is {color}, not {key} {expected}");
            }
        }
    }

    // One row selected and another pointed at, saved when a capture is asked for.
    public static void Capture(ListBox list, ListBoxItem selected, ListBoxItem pointedAt, string fixture, string name)
    {
        if (!HeadlessCapture.IsRequested)
            return;

        TopLevel topLevel = TopLevel.GetTopLevel(list)!;
        topLevel.SetRenderScaling(2);
        HeadlessTestHelpers.Render(4);
        FrameClock.SkipMotion(topLevel);
        list.SelectedItem = selected.DataContext;
        topLevel.MouseMove(Center(pointedAt, topLevel));
        HeadlessTestHelpers.Render(4);
        FrameClock.SkipMotion(topLevel);
        HeadlessCapture.SaveIfRequested(list, fixture, name);
        topLevel.SetRenderScaling(1);
        HeadlessTestHelpers.Render(4);
    }

    private static void Put(ListBox list, ListBoxItem row, ListBoxItem other, RowState state, Func<bool>? isSelectionOver)
    {
        TopLevel topLevel = TopLevel.GetTopLevel(list)!;
        bool selected = state is RowState.Selected or RowState.SelectedAndPointedAt;
        bool pointedAt = state is RowState.PointedAt or RowState.SelectedAndPointedAt;
        list.SelectedItem = (selected ? row : other).DataContext;
        if (isSelectionOver is not null)
        {
            SpinWait.SpinUntil(() =>
            {
                HeadlessTestHelpers.Settle();
                return isSelectionOver();
            }, TestLimits.Hang);
        }

        // What a press of the pointer sets, without the click that would follow it.
        ((IPseudoClasses)row.Classes).Set(":pressed", state == RowState.Pressed);
        topLevel.MouseMove(pointedAt ? Center(row, topLevel) : new Point(topLevel.ClientSize.Width - 1, topLevel.ClientSize.Height - 1));
        HeadlessTestHelpers.Render(2);
        Assert.That((row.IsSelected, row.IsPointerOver), Is.EqualTo((selected, pointedAt)), $"{state} {Name(row)}");
    }

    private static Point Center(Visual visual, TopLevel topLevel)
        => HeadlessTestHelpers.Center(visual, topLevel);

    // The texts and icons of the row. What an icon is drawn with counts as the icon.
    private static Control[] Marks(ListBoxItem row) =>
    [
        .. row.GetVisualDescendants().OfType<Control>()
            .Where(control => IsMark(control) && control.IsEffectivelyVisible
                && !control.GetVisualAncestors().TakeWhile(ancestor => ancestor != row).OfType<Control>().Any(IsMark))
    ];

    private static bool IsMark(Control control)
        => control is TextBlock { Text.Length: > 0 } or FluentIcon or PathIcon or FAIconElement or FAProgressRing;

    private static string Describe(Control mark) => mark switch
    {
        TextBlock text => $"text '{text.Text}'",
        FluentIcon icon => $"icon {icon.Icon}",
        _ => mark.GetType().Name,
    };

    private static string Name(ListBoxItem row)
        => row.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Text is { Length: > 0 })?.Text ?? "?";

    // The color that FluentAvalonia gives what inherits it from a row in this state.
    private static string RowBrush(RowState state) => state switch
    {
        RowState.Selected => "ListViewItemForegroundSelected",
        RowState.PointedAt => "ListViewItemForegroundPointerOver",
        RowState.SelectedAndPointedAt => "ListViewItemForegroundSelectedPointerOver",
        RowState.Pressed => "ListViewItemForegroundPressed",
        _ => "ListViewItemForeground",
    };

    private static ContentPresenter Presenter(ListBoxItem row) => row.GetVisualDescendants().OfType<ContentPresenter>()
        .First(presenter => presenter.Name == "PART_ContentPresenter" && presenter.TemplatedParent == row);

    // What a visual is drawn on: the backgrounds from the top level down to it, the fill of its row among them. A popup's root
    // has none of its own, so that only what is opaque above it counts.
    private static Color Ground(TopLevel topLevel, Visual visual)
    {
        Color color = topLevel.Background is ISolidColorBrush window ? ColorOf(window) : Colors.Black;
        foreach (Visual painted in visual.GetVisualAncestors().Reverse().Append(visual))
        {
            IBrush? background = painted switch
            {
                Border border => border.Background,
                Panel panel => panel.Background,
                ContentPresenter presenter => presenter.Background,
                _ => null,
            };
            if (background is ISolidColorBrush solid)
                color = Over(ColorOf(solid), color);
        }

        return color;
    }

    private static Color Over(Color top, Color under)
    {
        double alpha = top.A / 255.0;
        return Color.FromRgb(Mix(top.R, under.R), Mix(top.G, under.G), Mix(top.B, under.B));

        byte Mix(byte color, byte background) => (byte)Math.Round(background + (color - background) * alpha);
    }

    private static Color ColorOf(object? brush)
    {
        var solid = (ISolidColorBrush)brush!;
        Color color = solid.Color;
        return Color.FromArgb((byte)Math.Round(color.A * solid.Opacity), color.R, color.G, color.B);
    }

    private static Color Resource(TopLevel topLevel, ThemeVariant theme, string key)
    {
        Assert.That(topLevel.TryFindResource(key, theme, out object? brush), Is.True, $"{key} in {theme}");
        return ColorOf(brush);
    }

    // As WCAG measures it, from 1 to 21. A color with an alpha is taken over what is behind it.
    private static double Contrast(Color color, Color behind)
    {
        double first = Luminance(Over(color, behind)), second = Luminance(behind);
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);

        static double Luminance(Color color) => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

        static double Linear(byte channel)
        {
            double value = channel / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
    }
}
