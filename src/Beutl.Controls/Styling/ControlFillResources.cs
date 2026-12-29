using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using FluentAvalonia.Styling;

namespace Beutl.Controls.Styling;

// Gives the boxes, buttons and switches of every screen the look of the fields in the property panel, a faint fill and no
// border, by answering for FluentAvalonia's keys with the brushes of ControlFills.axaml. A theme that brings a key of its own
// keeps it, and high contrast keeps all of FluentAvalonia's, which draw borders.
internal sealed class ControlFillResources : ResourceProvider
{
    private const string Field = "PropertyFieldBackground";
    private const string Heading = "PropertyHeadingBackground";
    private const string Off = "SwitchOffBackground";
    private const string NoBorder = "PropertyFieldBorderBrush";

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
            // The accent brush can be replaced without changing the theme variant.
            if (name == "BeutlSelectionIndicatorBrush")
                return app.TryGetResource("AccentFillColorDefaultBrush", theme, out value);

            if (s_brushes.TryGetValue(name, out string? brush))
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
            ["TextControlBackgroundFocused"] = Field,
            ["TextControlBorderBrushFocused"] = "AccentFillColorDefaultBrush",
            ["ComboBoxBackgroundFocused"] = Field,
            ["SplitButtonBorderBrushDivider"] = Off,
            // What opens has a fill behind its heading alone.
            ["ExpanderHeaderBackground"] = Heading,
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
            foreach (string box in (string[])["TextControl", "ComboBox", "CalendarDatePicker", "DatePickerButton", "TimePickerButton"])
            {
                // A text box has no pressed look.
                if (isPressed && box == "TextControl") continue;

                brushes[$"{box}Background{state}"] = isPressed ? Field : Field + state;
                brushes[$"{box}BorderBrush{state}"] = NoBorder;
            }

            foreach (string button in (string[])["Button", "RepeatButton", "ToggleButton", "SplitButton"])
            {
                brushes[$"{button}Background{state}"] = Heading + state;
                brushes[$"{button}BorderBrush{state}"] = NoBorder;
            }

            brushes[$"ToggleButtonBorderBrushIndeterminate{state}"] = NoBorder;
            foreach ((string fill, string stroke) in ((string, string)[])
                     [
                         ("CheckBoxCheckBackgroundFillUnchecked", "CheckBoxCheckBackgroundStrokeUnchecked"),
                         ("RadioButtonOuterEllipseFill", "RadioButtonOuterEllipseStroke"),
                         ("ToggleSwitchFillOff", "ToggleSwitchStrokeOff"),
                     ])
            {
                brushes[fill + state] = isPressed ? Off : Off + state;
                brushes[stroke + state] = NoBorder;
            }
        }

        return brushes;
    }
}
