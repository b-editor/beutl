using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Where the parts of an editor lie in the element panel, for the views that other places show too.
internal static class FieldLayout
{
    // Between the edge of a field and its text. A text without a field starts at the edge itself.
    public const double TextInset = 11;

    // The same in a node, where every name leaves room for the arrow of those that open, with or without a field.
    public const double NodeTextInset = TextInset + 4;

    // From the edge of a row to a name after a grip or an arrow, and to one after both. A grip starts where a text would.
    public const double SecondInset = TextInset + 16;
    public const double ThirdInset = SecondInset + 16;

    // The area that drags a row by its grip, which is in the middle of it.
    public const double GripWidth = 26;

    // Between the edge of a field and the box of a 24 px button at its end, whose icon then lies under those of the fields.
    private const double ButtonInset = 6;

    // Of what opens below a heading.
    public static readonly Thickness Content = new(0, PropertyFieldsPanel.Gap, 0, ButtonInset);

    public static readonly ITemplate<Panel?> Rows = new FuncTemplate<Panel?>(() =>
    {
        var rows = new StackPanel();
        Space(rows);
        return rows;
    });

    // Starts a text that has no field at the edge of the panel, and in a node with the names. The other margins are those given.
    public static void PlaceText(Layoutable text, Thickness margin)
        => text[!Layoutable.MarginProperty] = text.GetObservable(PropertyFieldsPanel.IsInNodeProperty)
            .Select(isInNode => new Thickness(isInNode ? NodeTextInset : 0, margin.Top, margin.Right, margin.Bottom))
            .ToBinding();

    // Puts the rows as far apart as the fields around them are.
    public static void Space(StackPanel rows)
        => rows[!StackPanel.SpacingProperty] = rows.GetObservable(PropertyFieldsPanel.IsInNodeProperty)
            .Select(_ => PropertyFieldsPanel.GapIn(rows))
            .ToBinding();

    // Shows the items of a list as rows of the panel, or nothing while it has none.
    public static void FitRows(ItemsControl items)
    {
        items.ItemsPanel = Rows;
        items.Margin = Content;
        items[!Visual.IsVisibleProperty] = new Binding("!!Items.Count") { FallbackValue = false };
    }

    // Puts rows that have headings of their own one step in from the heading they open below.
    public static void Indent(Control rows)
    {
        rows.Margin = new Thickness(TextInset, rows.Margin.Top, 0, rows.Margin.Bottom);
        rows.AttachedToVisualTree += (_, _) => PropertyFieldPanel.SetIndent(
            rows, (rows.GetVisualParent<Control>() is { } parent ? PropertyFieldPanel.GetIndent(parent) : 0) + TextInset);
    }

    // The choices of an editor as icons, without the box of a field, or null without an editor.
    public static Control? CreateIcons(IPropertyEditorContext? context)
    {
        if (context is null
            || !PropertyEditorHost.TryCreateControl(context, PropertyEditorSurface.Field, out Control? control))
        {
            return null;
        }

        control.DataContext = context;
        ((control as PropertyLinkRow)?.Editor ?? control).Classes.Add("icons-only");
        return control;
    }

    // Leaves room for a grip before the names of the fields in row.
    public static void FitGrip(Control row) => PropertyFieldPanel.SetGripWidth(row, SecondInset - TextInset);

    // Makes heading, in the grid of its row, as wide as the fields, with the row's buttons over its end.
    public static void FitHeading(ToggleButton heading, Control buttons, int count)
    {
        const double ButtonSize = 24;
        const double ButtonGap = 4;
        heading[!StyledElement.ThemeProperty] = new DynamicResourceExtension("PropertyHeadingToggleButton");
        // Within the border.
        heading.Padding = new Thickness(ThirdInset - 1, 0, ButtonInset + count * (ButtonSize + ButtonGap), 0);
        Grid.SetColumnSpan(heading, ((Grid)heading.Parent!).ColumnDefinitions.Count);
        buttons.Margin = new Thickness(ButtonGap, 0, ButtonInset, 0);
        buttons.VerticalAlignment = VerticalAlignment.Center;
    }
}
