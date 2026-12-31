using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using FluentAvalonia.Styling;

namespace Beutl.Controls.Styling;

// Gives the boxes, buttons and switches of every screen the look of the fields in the property panel, a faint fill and no
// border, by answering for FluentAvalonia's keys with the color tokens of the theme. A theme that brings a key of its own keeps
// it, and high contrast keeps all of FluentAvalonia's, which draw borders.
internal sealed class ControlFillResources : ResourceProvider
{
    private const string Rest = "FillRestBrush";
    private const string PointerOver = "FillHoverBrush";
    private const string Weak = "FillPressedBrush";
    private const string Off = "SwitchOffBackground";
    private const string NoBorder = "PropertyFieldBorderBrush";

    // The names that the views and the themes use for the parts of the property panel.
    private static readonly Dictionary<string, string> s_names = new()
    {
        ["PropertyFieldNameForeground"] = "TextFieldNameBrush",
        ["PropertyFieldBackground"] = Rest,
        ["PropertyFieldBackgroundPointerOver"] = PointerOver,
        ["PropertyFieldBackgroundDisabled"] = Weak,
        ["PropertyHeadingBackground"] = Rest,
        ["PropertyHeadingBackgroundPointerOver"] = PointerOver,
        ["PropertyHeadingBackgroundPressed"] = Weak,
        ["PropertyHeadingBackgroundDisabled"] = Weak,
        [Off] = "FillOffBrush",
        ["SliderTrackBackground"] = "FillOffBrush",
        // Not the token, as a theme can replace FluentAvalonia's brush alone.
        ["BeutlSelectionIndicatorBrush"] = "AccentFillColorDefaultBrush",
    };

    private static readonly Dictionary<string, string> s_brushes = CreateBrushes();

    public override bool HasResources => true;

    // FluentAvalonia's keys that take another brush here.
    internal static IReadOnlyDictionary<string, string> Brushes => s_brushes;

    public override bool TryGetResource(object key, ThemeVariant? theme, out object? value)
    {
        if (key is string name
            && theme != FluentAvaloniaTheme.HighContrastTheme
            && Application.Current is { } app)
        {
            if (s_brushes.TryGetValue(name, out string? brush) || s_names.TryGetValue(name, out brush))
                return app.TryGetResource(brush, theme, out value);
        }

        value = null;
        return false;
    }

    private static Dictionary<string, string> CreateBrushes()
    {
        var brushes = new Dictionary<string, string>
        {
            // Only the box whose text is being edited has an outline.
            ["TextControlBackgroundFocused"] = Rest,
            ["TextControlBorderBrushFocused"] = "AccentBrush",
            ["ComboBoxBackgroundFocused"] = Rest,
            ["SplitButtonBorderBrushDivider"] = Off,
            // What opens has a fill behind its heading alone. A theme can give headings and buttons other brushes than fields.
            ["ExpanderHeaderBackground"] = "PropertyHeadingBackground",
            ["ExpanderHeaderBorderBrush"] = NoBorder,
            ["ExpanderHeaderBorderPointerOverBrush"] = NoBorder,
            ["ExpanderHeaderBorderPressedBrush"] = NoBorder,
            ["ExpanderHeaderDisabledBorderBrush"] = NoBorder,
            ["ExpanderContentBackground"] = "ControlFillColorTransparentBrush",
            ["ExpanderContentBorderBrush"] = NoBorder,
            ["SliderTrackFill"] = "SliderTrackBackground",
            ["SliderTrackFillPointerOver"] = "SliderTrackBackground",
            ["SliderTrackFillPressed"] = "SliderTrackBackground",
        };

        foreach (string state in (string[])["", "PointerOver", "Pressed", "Disabled"])
        {
            bool isPressed = state == "Pressed";
            string fill = state switch { "" => Rest, "PointerOver" => PointerOver, _ => Weak };
            foreach (string box in (string[])["TextControl", "ComboBox", "CalendarDatePicker", "DatePickerButton", "TimePickerButton"])
            {
                // A text box has no pressed look.
                if (isPressed && box == "TextControl") continue;

                brushes[$"{box}Background{state}"] = isPressed ? Rest : fill;
                brushes[$"{box}BorderBrush{state}"] = NoBorder;
            }

            foreach (string button in (string[])["Button", "RepeatButton", "ToggleButton", "SplitButton"])
            {
                brushes[$"{button}Background{state}"] = $"PropertyHeadingBackground{state}";
                brushes[$"{button}BorderBrush{state}"] = NoBorder;
            }

            brushes[$"ToggleButtonBorderBrushIndeterminate{state}"] = NoBorder;
            foreach ((string off, string stroke) in ((string, string)[])
                     [
                         ("CheckBoxCheckBackgroundFillUnchecked", "CheckBoxCheckBackgroundStrokeUnchecked"),
                         ("RadioButtonOuterEllipseFill", "RadioButtonOuterEllipseStroke"),
                         ("ToggleSwitchFillOff", "ToggleSwitchStrokeOff"),
                     ])
            {
                brushes[off + state] = isPressed ? Off : Off + state;
                brushes[stroke + state] = NoBorder;
            }
        }

        return brushes;
    }
}
