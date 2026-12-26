using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Beutl.Controls.PropertyEditors;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.Views;

// The parts every Generative UI card is built from, so the kinds share one look: the surface is the only card, so nothing
// inside it draws a frame of its own. Its parts are set apart by spacing, plain headers and at most thin dividers; fills are
// kept for what they mean (images, scopes, curves, badges and a callout's severity), and secondary controls use
// a thin outline instead of competing with the card's one filled primary action.
internal static class AgentCardChrome
{
    // The spacing scale of every card: 12 of padding around the surface and between columns of a grid, 8 between the
    // sections of a card, and 4 between the parts of a section.
    public const double GridGutter = 12;
    public const double SectionGap = 8;
    public const double SectionSpacing = 4;
    public const double HeaderButtonSize = 26;

    public static Border Divider()
    {
        var divider = new Border { Height = 1 };
        divider.Bind(Border.BackgroundProperty, divider.GetResourceObservable("DividerStrokeColorDefaultBrush"));
        return divider;
    }

    // Items with a divider between each two.
    public static StackPanel DividedList(IEnumerable<Control> items, double spacing = SectionSpacing)
    {
        var list = new StackPanel { Spacing = spacing };
        foreach (Control item in items)
        {
            if (list.Children.Count > 0)
                list.Children.Add(Divider());
            list.Children.Add(item);
        }
        return list;
    }

    // A section's title on one line; what else there is to say about it is its tooltip.
    public static TextBlock SectionHeader(string title, string? tip = null)
    {
        TextBlock header = Line(title, tip);
        header.FontSize = 12.5;
        header.FontWeight = FontWeight.SemiBold;
        header.VerticalAlignment = VerticalAlignment.Center;
        return header;
    }

    // One line of text cut short with an ellipsis; the tooltip holds the whole text, or tip when one is given.
    public static TextBlock Line(string text, string? tip = null, string? className = null)
    {
        var line = new TextBlock
        {
            Text = text,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        if (className is not null)
            line.Classes.Add(className);
        ToolTip.SetTip(line, string.IsNullOrWhiteSpace(tip) ? text : tip);
        return line;
    }

    // A short state such as "Not found" beside its icon; the tooltip explains it.
    public static Control Note(string name, Icon icon, string label, string explanation)
    {
        var text = new TextBlock
        {
            Name = name,
            Text = label,
            Classes = { "agent-caption" },
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var note = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Background = Brushes.Transparent,
            Children =
            {
                new FluentIcon
                {
                    Icon = icon,
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                text,
            },
        };
        note.Bind(TextElement.ForegroundProperty, note.GetResourceObservable("TextFillColorSecondaryBrush"));
        ToolTip.SetTip(note, explanation);
        AutomationProperties.SetHelpText(note, explanation);
        return note;
    }

    // A small info glyph whose tooltip holds help text.
    public static Control InfoGlyph(string help)
    {
        var glyph = new Border
        {
            Name = "InfoGlyph",
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FluentIcon { Icon = Icon.Info, FontSize = 13 },
        };
        glyph.Bind(TextElement.ForegroundProperty, glyph.GetResourceObservable("TextFillColorTertiaryBrush"));
        ToolTip.SetTip(glyph, help);
        AutomationProperties.SetHelpText(glyph, help);
        return glyph;
    }

    // A section's header with its icon buttons on the right.
    public static Grid HeaderRow(Control header, params Control[] buttons)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        row.Children.Add(header);
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Top,
        };
        foreach (Control button in buttons)
            panel.Children.Add(button);
        Grid.SetColumn(panel, 1);
        row.Children.Add(panel);
        return row;
    }

    // A property editor in the Object Property tab keeps a margin of 4 and its template insets its parts by 4 more, the
    // tab's row padding. A card has its own padding, so the editor is drawn out by those 8 to line its label and its last
    // part up with the card's content edges.
    public static PropertyEditor? FitEditor(Control view)
    {
        if (
            (view as PropertyEditor ?? view.GetLogicalDescendants().OfType<PropertyEditor>().FirstOrDefault())
            is not { } editor
        )
            return null;
        editor.Margin = new Thickness(-4, 0);
        return editor;
    }

    public static void UseQuietActionTheme(Button button) =>
        button.Bind(StyledElement.ThemeProperty, button.GetResourceObservable("AgentCardActionTheme"));

    // An icon-only button for a section header; its label is its tooltip and its accessible name.
    public static Button IconButton(string? name, Icon icon, string label)
    {
        var button = new Button
        {
            Name = name,
            Width = HeaderButtonSize,
            Height = HeaderButtonSize,
            Padding = default,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new FluentIcon { Icon = icon, FontSize = 14 },
        };
        UseQuietActionTheme(button);
        ToolTip.SetTip(button, label);
        AutomationProperties.SetName(button, label);
        return button;
    }

    public static ToggleButton IconToggle(string name, Icon icon, string label, string tip)
    {
        var toggle = new ToggleButton
        {
            Name = name,
            Width = HeaderButtonSize,
            Height = HeaderButtonSize,
            Padding = default,
            Content = new FluentIcon { Icon = icon, FontSize = 14 },
        };
        UseQuietActionTheme(toggle);
        ToolTip.SetTip(toggle, tip);
        AutomationProperties.SetName(toggle, label);
        return toggle;
    }

    // An icon with a label, as text buttons in cards show it.
    public static StackPanel IconLabel(Icon icon, string label) =>
        new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Children =
            {
                new FluentIcon
                {
                    Icon = icon,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                new TextBlock
                {
                    Text = label,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };

    // A text button: filled with the accent when it is the card's primary action, outlined otherwise.
    public static Button TextButton(string? name, Icon icon, string label, bool primary)
    {
        var button = new Button
        {
            Name = name,
            Padding = new Thickness(8, 4),
            MinHeight = 28,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = IconLabel(icon, label),
        };
        if (primary)
            button.Classes.Add("accent");
        else
            UseQuietActionTheme(button);
        AutomationProperties.SetName(button, label);
        return button;
    }
}
